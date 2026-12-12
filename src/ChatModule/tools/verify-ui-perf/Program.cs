// ─────────────────────────────────────────────────────────────────────────────
// verify-ui-perf —— Agent UI 性能契约（2026-11-15 P0）
//
// 为什么要有它：这些优化全是「改完不报错、但过两个月被顺手改回去」的形状规则。
// 静态看代码看不出「流式期间 MarkdownViewer 会不会被重新赋值」，所以把形状钉成断言：
//   U1-U4   流式渲染：数据真源 Content / 轻量预览 StreamingText / 排版真源 RenderedMarkdown
//   U5-U6   日志：单一后台写线程，UI 线程不碰 FileStream
//   U7-U9   大参数、缩略图、剪贴板：单点截断与不阻塞
//   U10-U11 序列化与字符预算：静态 options、工具回执计入账本
//   U12     运行时：队列化之后日志仍然一行不丢
//   U13     本套件必须进总入口（铁律：不在总入口里 = 没写）
//
// ★ 判前一律 CodeOnly()：源码里有大段解释性注释，注释里出现的旧形状会误判为命中。
// ─────────────────────────────────────────────────────────────────────────────

using Core.Services;
using Shared.Helpers;
using Core.Helpers;
using System.IO;

namespace VerifyUiPerf;

internal static class Program
{
    private static int _pass, _fail;

    private static void Check(string name, bool ok, string? detail = null)
    {
        if (ok) { _pass++; Console.WriteLine($"  PASS  {name}"); }
        else { _fail++; Console.WriteLine($"  FAIL  {name}{(detail is null ? "" : "  → " + detail)}"); }
    }

    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "TestStudio.slnx"))) return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("找不到仓库根（TestStudio.slnx）");
    }

    private static string Read(string rel) => File.ReadAllText(Path.Combine(Root(), rel));

    private static bool Exists(string rel) => File.Exists(Path.Combine(Root(), rel));

    private static int CountOccurrences(string text, string token)
    {
        int n = 0, i = 0;
        while ((i = text.IndexOf(token, i, StringComparison.Ordinal)) >= 0) { n++; i += token.Length; }
        return n;
    }

    /// <summary>逐行去注释（不整段正则吃块注释 —— 会一路吞到下一个 */ 让断言静默失真）。</summary>
    private static string CodeOnly(string text, bool xaml = false)
    {
        var sb = new System.Text.StringBuilder();
        bool inBlock = false;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw;
            if (xaml)
            {
                int open;
                while ((open = line.IndexOf("<!--", StringComparison.Ordinal)) >= 0)
                {
                    int close = line.IndexOf("-->", open + 4, StringComparison.Ordinal);
                    if (close < 0) { line = line[..open]; inBlock = true; break; }
                    line = line[..open] + line[(close + 3)..];
                }
                if (inBlock)
                {
                    int close2 = line.IndexOf("-->", StringComparison.Ordinal);
                    if (close2 >= 0) { line = line[(close2 + 3)..]; inBlock = false; }
                    else continue;
                }
            }
            else
            {
                if (inBlock)
                {
                    int close = line.IndexOf("*/", StringComparison.Ordinal);
                    if (close < 0) continue;
                    line = line[(close + 2)..];
                    inBlock = false;
                }
                int open = line.IndexOf("/*", StringComparison.Ordinal);
                // ★ 2026-11-29：两种"不是块注释"的假阳性，旧实现都会静默吃掉后面所有代码：
                //   ① 字符串字面量里的 "/**"（如 glob 路径 "logs/archive/**"）；
                //   ② 注释里的路径写法（如 /// `sessions/*.jsonl`，注释行本身就含 "/*"）。
                if (open >= 0)
                {
                    var lineComment = line.IndexOf("//", StringComparison.Ordinal);
                    if (InsideStringLiteral(line, open)
                        || line.TrimStart().StartsWith("//", StringComparison.Ordinal)
                        || (lineComment >= 0 && lineComment < open))
                        open = -1;
                }
                if (open >= 0)
                {
                    int close = line.IndexOf("*/", open + 2, StringComparison.Ordinal);
                    if (close >= 0) line = line[..open] + line[(close + 2)..];
                    else { line = line[..open]; inBlock = true; }
                }
                if (line.TrimStart().StartsWith("//", StringComparison.Ordinal)) continue;
            }
            sb.AppendLine(line.TrimEnd('\r'));
        }
        return sb.ToString();
    }

    /// <summary>
    /// <paramref name="pos"/> 是否落在字符串字面量内（按未转义双引号计数，奇数＝在字符串里）。
    /// 用来区分 <c>"logs/archive/**"</c> 这种字面量与真正的块注释开头。
    /// </summary>
    private static bool InsideStringLiteral(string line, int pos)
    {
        int quotes = 0;
        for (int i = 0; i < pos && i < line.Length; i++)
        {
            if (line[i] == '\\') { i++; continue; }   // 跳过转义字符
            if (line[i] == '"') quotes++;
        }
        return quotes % 2 == 1;
    }

    /// <summary>取某个方法的大括号体，用来判定「这个方法里有没有同步 IO」。</summary>
    private static string Body(string code, string signature)
    {
        int at = code.IndexOf(signature, StringComparison.Ordinal);
        if (at < 0) return "";
        int open = code.IndexOf('{', at);
        if (open < 0) return "";
        int depth = 0;
        for (int i = open; i < code.Length; i++)
        {
            if (code[i] == '{') depth++;
            else if (code[i] == '}' && --depth == 0) return code[open..(i + 1)];
        }
        return "";
    }

    private static int Main()
    {
        Console.WriteLine("===== verify-ui-perf：Agent UI 性能契约 =====");
        string root = Root();

        // ── U1-U4 流式渲染：三条真源各司其职 ──────────────────────────────
        string xaml = CodeOnly(Read("src/ChatModule/Views/ChatPanel.xaml"), xaml: true);
        Check("U1 流式模板有纯文本预览层，且排版绑的是派生真源而非 Content",
            xaml.Contains("x:Name=\"StreamingText\"")
            && xaml.Contains("Text=\"{Binding StreamingText}")
            && xaml.Contains("Markdown=\"{Binding ExpandedMarkdown}\""),
            "缺 StreamingText 层或 MdViewer 仍直接绑 Content（会每 150ms 全量重解析）");

        Check("U2 IsStreaming 触发器在流式期间隐藏 MdViewer、显示纯文本预览",
            xaml.Contains("<DataTrigger Binding=\"{Binding IsStreaming}\" Value=\"True\">")
            && xaml.Contains("TargetName=\"MdViewer\"")
            && xaml.Contains("TargetName=\"StreamingText\""),
            "缺 DataTrigger，两层会同时渲染");

        string chatItem = CodeOnly(Read("src/Core/Models/ChatItem.cs"));
        Check("U3 ChatItem 有 StreamingText / RenderedMarkdown，且 Content setter 联动排版真源",
            chatItem.Contains("public string StreamingText")
            && chatItem.Contains("public string RenderedMarkdown")
            && chatItem.Contains("RenderedMarkdown = value"),
            "历史消息或结束态会显示空白");

        string vm = CodeOnly(Read("src/ChatModule/ViewModels/ChatPanelViewModel.cs"));
        int backgroundFlushes = vm.Split("BeginInvoke(DispatcherPriority.Background").Length - 1;
        Check("U4 流式刷新写轻量预览、两路 BeginInvoke 都用 Background 优先级",
            vm.Contains("aiItem.StreamingText =")
            && vm.Contains("MarkdownPlainText.ToReadable")
            && backgroundFlushes >= 2,
            $"Background 刷新点={backgroundFlushes}（正文/思考各需 1 处）");

        // ★★ 2026-11-15：真机「回复尾部消失」的回归。
        //   流式刷新走 Background 排队，收尾走 InvokeAsync（Normal）⇒ 收尾先执行、旧快照后执行，
        //   而 ChatItem.Content 的 setter 联动 RenderedMarkdown ⇒ 气泡被重绘成截断版且不会自愈。
        //   判据只能钉「代次闸门存在」，因为这条 bug 的成因是**调度优先级顺序**，单测里没有真实 Dispatcher。
        Check("U4b 流式刷新有代次闸门：迟到的旧快照不许覆盖收尾正文",
            vm.Contains("if (seq <= appliedSeq) return;")
            && vm.Contains("if (seq <= appliedReasonSeq) return;")
            && vm.Contains("appliedSeq = finalSeq;")
            && vm.Contains("appliedReasonSeq = finalReasonSeq;"),
            "收尾写完完整正文后，仍排在队列里的 Background 旧快照会把 Content/RenderedMarkdown 盖回截断版"
            + "（用户看到：回复停在半句，且永远不补回来）");

        // ── U5-U6 日志：单一后台写线程 ────────────────────────────────────
        string appLogs = CodeOnly(Read("src/Core/Helpers/AppLogFiles.cs"));
        string appendBody = Body(appLogs, "public static void AppendLines(");
        Check("U5 AppLogFiles 走后台单写线程队列，AppendLines 内不开文件句柄",
            appLogs.Contains("BlockingCollection")
            && appLogs.Contains("IsBackground = true")
            && appLogs.Contains("ManualResetEventSlim")
            && !appendBody.Contains("new FileStream")
            && !appendBody.Contains("File.AppendAllText"),
            "日志落盘仍在调用线程（UI 线程）同步执行");

        string logService = CodeOnly(Read("src/Core/Services/LogService.cs"));
        string writeBody = Body(logService, "private static void WriteLogsToDisk(");
        Check("U6 LogService 落盘只入队，UI 线程不碰 FileStream",
            writeBody.Contains("AppLogFiles.AppendLines")
            && !writeBody.Contains("new FileStream")
            && !writeBody.Contains("File.AppendAllText")
            && !writeBody.Contains("File.WriteAllText"),
            "UI flush 里仍有同步磁盘写");

        // ── U7-U9 单点截断 / 缩略图 / 不阻塞 ──────────────────────────────
        string agentService = CodeOnly(Read("src/Agent/Services/AgentService.cs"));
        string promptBody = Body(agentService, "private ToolApprovalPrompt BuildApprovalPrompt(");
        Check("U7 审批弹窗参数有上限，且 BuildApprovalPrompt 两路预览都过截断函数",
            agentService.Contains("MaxApprovalPreviewChars")
            && promptBody.Contains("TruncateForApproval(")
            && promptBody.Split("TruncateForApproval(").Length - 1 >= 2,
            "几万字符参数 JSON 会进 TextBox 做整段换行测量");

        const string thumbRel = "src/Shared/Converters/AttachmentThumbnailConverter.cs";
        string thumb = Exists(thumbRel) ? CodeOnly(Read(thumbRel)) : "";
        Check("U8 附件缩略图按显示尺寸解码（DecodePixelWidth），不走原图全尺寸",
            thumb.Contains("DecodePixelWidth =")
            && thumb.Contains("BitmapImage")
            && xaml.Contains("AttachmentThumbnailConverter"),
            "缺缩略图转换器或 XAML 仍直接绑 FilePath");

        string clipboard = CodeOnly(Read("src/ChatModule/Helpers/ClipboardImagePaste.cs"));
        Check("U9 剪贴板重试不再 Thread.Sleep 冻结 UI 线程",
            !clipboard.Contains("Thread.Sleep"),
            "UI 线程退避最多可累计约 480ms 冻结");

        // ── U10-U11 序列化与字符预算 ──────────────────────────────────────
        string history = CodeOnly(Read("src/Agent/Providers/VectorChatHistoryProvider.cs"));
        string middlewares = CodeOnly(Read("src/Agent/Middlewares/AgentMiddlewares.cs"));
        Check("U10 两处 JsonSerializerOptions 都是静态只读（不再每次 new）",
            history.Contains("static readonly JsonSerializerOptions")
            && middlewares.Contains("static readonly JsonSerializerOptions")
            && !history.Contains("=> new JsonSerializerOptions")
            && !middlewares.Contains("=> new JsonSerializerOptions"),
            "每请求新建 options 会让 JsonSerializer 元数据缓存失效");

        // ★ 2026-12-04（P1-6）：预算单位从字符改成 token，方法随之改名
        //   `CountChars` → `CountTokens`。断言要跟着指向新名字，但**要钉的东西没变**：
        //   工具回执（Text 为空的 tool 消息）必须计入账本，否则预算永不触发裁剪。
        string countBody = Body(history, "private static int CountTokens(");
        string trimBody = Body(history, "internal static List<MEAI.ChatMessage> TrimToBudget(");
        Check("U11 token 预算把工具回执（FunctionResultContent.Result）计入账本",
            history.Contains("MessageCost(")
            && countBody.Contains("MessageCost(")
            && trimBody.Contains("MessageCost(")
            && !trimBody.Contains("messages[i].Text?.Length"),
            "Text 为空的 tool 消息被算成 0，预算永不触发裁剪");

        // ── U12 运行时：队列化后一行不丢 ──────────────────────────────────
        {
            const string name = "_verify_ui_perf.log";
            string path = AppLogFiles.PathOf(name);
            try { if (File.Exists(path)) File.Delete(path); } catch { }
            string[] lines = ["UI_PERF_LINE_A", "UI_PERF_LINE_B", "UI_PERF_LINE_C"];
            AppLogFiles.AppendLines(name, lines);
            AppLogFiles.FlushAll();
            string written = File.Exists(path) ? File.ReadAllText(path) : "";
            Check("U12 后台队列 FlushAll 后日志一行不丢",
                lines.All(l => written.Contains(l)),
                $"实际写入: {written.Replace("\n", " / ")}");
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }

        // ── U13 总入口 ────────────────────────────────────────────────────
        string all = Read("src/ChatModule/tools/verify-all.sh");
        Check("U13 verify-ui-perf 已挂进 verify-all.sh 的 CORE 默认门禁",
            all.Contains("verify-ui-perf") && all.IndexOf("verify-ui-perf", StringComparison.Ordinal) < all.IndexOf("EXTRA=(", StringComparison.Ordinal),
            "套件不在总入口里 = 没写");

        // ── U14-U15 正文高度：折叠替代硬裁，间距紧凑化 ────────────────────
        // 实测依据见 tools/probe-md-height：360 硬裁掉长回复 21%/超长 38%，
        // 而内层 ScrollViewer 会抢滚轮；改纯文本只省 2.2%，压间距能省 22~30%。
        Check("U14 正文不再用内层 ScrollViewer 限高，改为 CollapsibleContent 折叠",
            !xaml.Contains("x:Name=\"ContentScroll\"")
            && xaml.Contains("<controls:CollapsibleContent")
            && xaml.Contains("IsExpanded=\"{Binding IsContentExpanded, Mode=TwoWay}\"")
            && xaml.Contains("EnableCollapse=\"{Binding IsStreaming,")
            && xaml.Contains("ElementName=ContentCollapse"),
            "内层滚动区会抢滚轮（FindScrollableInner 命中即 e.Handled），且静默裁内容");

        string compact = CodeOnly(Read("src/ChatModule/Helpers/MarkdownCompact.cs"));
        Check("U15 长回复终态自动收起，且 Markdown 紧凑化已挂载",
            chatItem.Contains("public bool IsContentExpanded")
            && chatItem.Contains("AutoCollapseChars")
            && xaml.Contains("chat:MarkdownCompact.IsEnabled=\"True\"")
            && compact.Contains("RemoveValueChanged")
            && compact.Contains("p.Margin = new Thickness(0, 0, 0, 4)")
            && compact.Contains("p.Padding = new Thickness(6, 4, 6, 4)"),
            "隐式 Paragraph 样式对 Markdig 不生效（实测 margin=40 仍 Δ=0），只能渲染后改 local value");

        // ── U30 聊天字号缩放全链路(2026-11-29)：配置→行为→XAML 挂载→命令→预览 ──
        // 五处缺一处即用户视角的"点了没反应/只看主消息不变"。判据同时覆盖：
        //  · 行为按「设计字号×Scale」重算且捕获设计值（幂等，反复调节不累乘）；
        //  · 两个 MarkdownViewer 都挂了 Scale（主回复 + 用户消息）；
        //  · 预览 TextBlock 绑定缩放字号（流式/折叠态字号要跟着变）。
        string fontScale = CodeOnly(Read("src/ChatModule/Helpers/MarkdownFontScale.cs"));
        string configModel = CodeOnly(Read("src/Core/Models/ConfigModel.cs"));
        Check("U30 聊天 Markdown 字号＝配置驱动全链路齐全",
            configModel.Contains("public double ChatFontSizeScale")
            && fontScale.Contains("DesignFontSizeProperty")
            && fontScale.Contains("design * scale")
            && fontScale.Contains("MarkdownDescriptor.AddValueChanged")
            && System.Text.RegularExpressions.Regex.IsMatch(xaml, "chat:MarkdownFontScale\\.Scale=")
            && xaml.Contains("Binding Data.ChatFontSizeScale")
            && xaml.Contains("Binding Data.ChatPreviewFontSize")
            // 2026-11-29 改为配置唯一入口：VM 启动时读 ConfigModel、运行期只读，无工具栏命令
            && vm.Contains("_storageService.ConfigModel.ChatFontSizeScale")
            && !vm.Contains("DecreaseChatFontCommand")
            && !vm.Contains("IncreaseChatFontCommand")
            && !vm.Contains("ResetChatFontCommand")
            && !xaml.Contains("FontScaleBtn"),
            "字号必须只从 Config.json 读（启动时夹取），行为/两处挂载/预览齐全；工具栏按钮与命令已移除");

        // U30b 标题字号基准(2026-11-29 首档 17/15/14/13 → 2026-12-03 再降一档 13/12/12/11)。
        // 对齐 CLI agent 的紧凑档：标题只比正文大 0~1px，靠颜色而非字号区分层级。
        // 两处样式(主消息 + 用户气泡)都要改，漏一处即气泡内标题仍偏大。
        int h1Count = System.Text.RegularExpressions.Regex.Matches(xaml, "Heading1StyleKey").Count;
        Check("U30b Markdown 标题字号基准＝13/12/12/11（两处样式齐全）",
            h1Count >= 2
            && System.Text.RegularExpressions.Regex.IsMatch(xaml,
                "Heading1StyleKey[\\s\\S]{0,220}?FontSize\" Value=\"13\"")
            && System.Text.RegularExpressions.Regex.IsMatch(xaml,
                "Heading2StyleKey[\\s\\S]{0,220}?FontSize\" Value=\"12\"")
            && System.Text.RegularExpressions.Regex.IsMatch(xaml,
                "Heading3StyleKey[\\s\\S]{0,220}?FontSize\" Value=\"12\"")
            && System.Text.RegularExpressions.Regex.IsMatch(xaml,
                "Heading4StyleKey[\\s\\S]{0,220}?FontSize\" Value=\"11\""),
            "标题 H1~H4 基准须为 13/12/12/11 且主消息与用户气泡两处都改，否则默认标题偏大");

        // U36 独立 Agent 控制台页签(2026-11-29)：真正的终端 agent 形态——输入直达 Agent，
        // 不经 shell。这是对"在 shell 里字符串拦截 /ask"那套 hack 的取代：
        //   零 shell 依赖 ⇒ 历史(↑)/粘贴/输入法全部不存在漏判问题。
        string agentVm = Read("src/LogModule/ViewModels/AgentConsoleViewModel.cs");
        string agentXaml = Read("src/LogModule/Views/AgentConsoleView.xaml");
        Check("U36 独立 Agent 控制台（TUI 页签，输入直达 Agent 不经 shell）",
            File.Exists(Path.Combine(Root(), "src/LogModule/Views/AgentConsoleView.xaml"))
            && File.Exists(Path.Combine(Root(), "src/LogModule/ViewModels/AgentConsoleViewModel.cs"))
            && Read("src/LogModule/Log.cs").Contains("AgentConsoleView, AgentConsoleViewModel")
            && Read("src/LogModule/ViewModels/LogPanelViewModel.cs").Contains("AgentConsoleRegion")
            && Read("src/LogModule/Views/LogPanel.xaml").Contains("AgentConsoleRegion")
            && agentXaml.Contains("InputBox_PreviewKeyDown")
            && Read("src/LogModule/Views/AgentConsoleView.xaml.cs").Contains("Key.Enter")
            && agentVm.Contains("SendStreamingAsync"),
            "独立 Agent 页签要注册 View/VM/Region 且有 Enter 发送 + 流式调用；缺一处即页面空白或不可用");

        // U37 Agent 控制台补齐 Claude Code / Codex 式能力(2026-11-29)：
        //  Markdown 富渲染 / 插话 Steer / token 用量 / 斜杠命令 / 停止。
        //  这些是"体验像真终端 agent"的关键，缺一项就退回"只会聊天的输入框"。
        Check("U37 Agent 控制台具备 Markdown/插话/停止/token/斜杠命令",
            agentXaml.Contains("markdig:MarkdownViewer")            // Markdown 富渲染
            && agentXaml.Contains("RenderedMarkdown")
            && agentXaml.Contains("AgentMarkdownStyle")
            && agentVm.Contains(".Steer(text)")                     // 插话
            && agentVm.Contains("LastPromptTokens")                 // token 用量
            && agentVm.Contains("HandleSlashCommand")               // 斜杠命令
            && agentVm.Contains("/cost") && agentVm.Contains("/context") && agentVm.Contains("/plan")
            && agentVm.Contains("CancellationTokenSource")          // 停止
            && agentVm.Contains("OperationCanceledException")
            && Read("src/LogModule/Views/AgentConsoleView.xaml.cs").Contains("Key.Escape"),
            "Agent 控制台要覆盖 Markdown 渲染/插话/停止/token/斜杠命令，缺一项体验就退回普通输入框");

        // U38 三项体验补齐(2026-11-29)：思考折叠 / 实时工具流 / 内联审批。
        //  这三项解决"看不见 Agent 在干什么"——工具调到一半卡住，旧版只有一个"正在回答"。
        string toolTrace = Read("src/Core/Models/AgentToolCallTrace.cs");
        string inlineBroker = Read("src/LogModule/Services/InlineApprovalBroker.cs");
        Check("U38 思考折叠＋实时工具流＋内联审批",
            // 思考折叠
            agentXaml.Contains("Expander") && agentVm.Contains("ai.Reasoning = snap")
            && agentXaml.Contains("HasReasoning")
            // 实时工具流：Core 模型 + AgentService 触发 + VM 消费
            && toolTrace.Contains("AgentToolCallPhase")
            && Read("src/Agent/Services/AgentService.cs").Contains("onToolCall(new AgentToolCallTrace")
            && agentVm.Contains("AgentToolCallPhase.Call")
            && agentVm.Contains("_pendingTools")
            // 内联审批：broker 实现 + 注入 + 卡片 UI
            && inlineBroker.Contains("IToolApprovalBroker")
            && inlineBroker.Contains("ManualResetEventSlim")
            && inlineBroker.Contains("fail-closed")
            && agentVm.Contains("approvalBroker: _approvalBroker")
            && agentXaml.Contains("IsApproval")
            && agentXaml.Contains("ApproveCommand")
            && agentVm.Contains("ResolveApproval"),
            "思考折叠/工具流/内联审批缺一项，用户就看不到 Agent 在干什么");

        // ── U39 思考区不留白 + 滚轮必须能用（2026-11-29 用户实测两条）──────────────
        // ① 思考文本曾写 MaxWidth="640"：WPF 里「有 MaxWidth 而 HorizontalAlignment 仍是
        //    Stretch」会被居中放在可用宽度内 ⇒ 展开后两侧大片空白，看着像内容错位。
        // ② 滚轮滚不动、必须拖滚动条：MarkdownViewer 内部 FlowDocumentScrollViewer 只要
        //    ScrollInfo 非空就 e.Handled=true（哪怕自己 ScrollableHeight=0），滚轮被吃掉。
        //    必须在 ScrollViewer 的隧道阶段抢先处理，且用 ScrollableHeight>0 跳过黑洞。
        string agentCode = CodeOnly(Read("src/LogModule/Views/AgentConsoleView.xaml.cs"));
        Check("U39 思考区不居中留白＋滚轮在正文上也能滚",
            // ① 思考区不得有 MaxWidth（造成居中的直接原因），且显式撑满
            !System.Text.RegularExpressions.Regex.IsMatch(agentXaml,
                "Reasoning\\}[\\s\\S]{0,200}?MaxWidth")
            && agentXaml.Contains("HorizontalContentAlignment=\"Stretch\"")
            // ② 滚轮：挂 PreviewMouseWheel + 像素步进 + 跳过 ScrollableHeight==0 的黑洞
            && agentXaml.Contains("PreviewMouseWheel=\"ChatScroll_PreviewMouseWheel\"")
            && agentCode.Contains("WheelPixelPerLine")
            && agentCode.Contains("ScrollableHeight > 0")
            && agentCode.Contains("FindScrollableInner")
            // 内容元素（TableCell/Run）不在可视树，直接 GetParent 会抛异常崩应用
            && agentCode.Contains("LogicalTreeHelper.GetParent"),
            "思考区一旦加 MaxWidth 就居中留白；滚轮不做隧道转发就被 MarkdownViewer 内部 ScrollViewer 吃掉（表现为只能拖滚动条）");

        // ── U40 执行类工具：退出码结构化 + 输出折叠（2026-11-29 用户实测）──────────
        // 事故形态：工具结果文本是「退出码：X（耗时）→ 沙箱目录 → 边界 → --- stdout ---
        //   → 几千字输出」。只显示 TruncateTrace 的 160 字单行摘要时，额度全被前三行
        //   样板吃光 —— 用户既看不到退出码，也看不到实际输出，只看到一堆样板文字。
        // 契约：退出码结构化（可上色）+ 原文详情走折叠面板，摘要不再承载样板行。
        string traceModel = Read("src/Core/Models/AgentToolCallTrace.cs");
        string chatItemCode = Read("src/Core/Models/ChatItem.cs");
        Check("U40 退出码结构化显示＋完整输出可折叠",
            traceModel.Contains("public int? ExitCode")
            && traceModel.Contains("public string? ResultDetail")
            && Read("src/Agent/Services/AgentService.cs").Contains("ExtractExitCode(resultText)")
            && Read("src/Agent/Services/AgentService.cs").Contains("ExitCode = ExtractExitCode")
            && Read("src/Agent/Services/AgentService.cs").Contains("MaxToolDetailChars")
            && chatItemCode.Contains("ToolDetail")
            && chatItemCode.Contains("IsToolDetailExpanded")
            && agentVm.Contains("t.ExitCode is int code")
            && agentVm.Contains("ToolStatus = status")
            && agentXaml.Contains("ToolStatusText")
            && agentXaml.Contains("展开输出")
            // 输出详情是要"读"的内容，配色/字号必须到正文级别（#9FB0C0+11 号在 #0D1117
            // 上偏灰发虚，用户实测看不清）
            && agentXaml.Contains("Foreground=\"#DCE6F0\"")
            && !agentXaml.Contains("Foreground=\"#9FB0C0\""),
            "退出码若仍混在 160 字摘要里，会被「沙箱目录/边界」样板行挤掉——用户既看不到退出码也看不到输出");

        // ── U41 Agent 控制台：跨重启记忆 + @ 文件引用（2026-11-29）──────────────
        // ① 没记忆：AgentService 的 _session 是进程内 AgentSession，
        //    RequirePerServiceCallChatHistoryPersistence 只把历史写进 chat_history.db，
        //    进程退出后没人把 session 取回来 ⇒ 重启后第一轮 msgCount 从 7 掉到 1。
        //    修法＝每轮 ExportSessionAsync 落盘（原子写），首次拿到实例时 ImportSessionAsync。
        //    标记必须挂在 **Agent 实例**上（ConditionalWeakTable）：VM 切页签会重建，
        //    按 VM 记标记会重复 Import，把记忆回退到上次落盘状态。
        // ② @ 文件引用从未实现过：需要工作区索引（有上限、后台建）+ 候选 + 键盘插入。
        Check("U41 控制台跨重启记忆＋@ 文件引用",
            agentVm.Contains("ExportSessionAsync")
            && agentVm.Contains("ImportSessionAsync")
            && agentVm.Contains("ConditionalWeakTable<IAgentService")
            && agentVm.Contains("agent-console-session.json")
            && agentVm.Contains("File.Move(tmp, SessionStatePath, overwrite: true)")
            && agentVm.Contains("_currentAgent?.ResetSession()")
            && agentVm.Contains("LoadHistoryAsync")
            // @ 文件引用
            && agentVm.Contains("class FileRefItem")
            && agentVm.Contains("MaxIndexedFiles")
            && agentVm.Contains("RefreshFileSuggestions")
            && agentXaml.Contains("IsFilePickerOpen")
            && agentXaml.Contains("FileSuggestions")
            && agentCode.Contains("ApplySelectedFileSuggestion")
            && agentCode.Contains("vm.IsFilePickerOpen"),
            "记忆不落盘＝重启即失忆（msgCount 从 7 掉到 1）；@ 无索引/无键盘接管则按键直接把半截路径发出去");

        // ── U42 @ 索引根 / 首次生效 / 技能与 MCP 开关（2026-11-29 用户实测三条）──────
        // ① 索引根错：用 `DataRoot.Resolve()`（= <exe>\TestStudio）@ 出来的是程序自己的
        //    Templates/McpServer/Workspaces —— 用户要的是**当前产品版本**目录。
        // ② 首次敲 @ 不生效：索引后台建，第一次 `_fileIndex == null` 直接返回且无回调。
        // ③ /skills、/mcp 落到 default 分支报"未知命令"；且切换必须重建 Agent
        //    （装配期定型），重建就必须搬会话状态，否则切个开关上下文全丢。
        Check("U42 @ 索引用产品版本目录＋首次索引回调＋/skills /mcp 可用",
            agentVm.Contains("ResolveIndexRoot")
            && agentVm.Contains("CurrentProductModel")
            && agentVm.Contains("_fileIndexRoot")
            && agentVm.Contains("RefreshFileSuggestions();")
            && !agentVm.Contains("var root = Core.Services.DataRoot.Resolve();")
            && agentVm.Contains("HandleToggleCommandAsync")
            && agentVm.Contains("case \"/skills\":")
            && agentVm.Contains("case \"/mcp\":")
            && agentVm.Contains("_hostedAgents.Replace(ConsoleAgentKey")
            // ★ 命令名只取首段：整行 "/skills on" 直接 switch 永远匹配不到 case "/skills"
            && agentVm.Contains("parts[0].ToLowerInvariant()"),
            "索引根用应用数据根＝@ 到的是程序自己的文件；索引不回调＝第一次敲 @ 没反应；开关不重建＝切了不生效，重建不搬会话＝丢上下文");

        // ── U43 @ 路径必须相对工具工作区根；命令异常不得静默（2026-11-29）──────────
        // ① 展示了「@ 添加的文件不正确、数量也不对」两个症状：
        //   · 路径错：插入的是相对**产品版本根**的短路径（TestCases/a.json），而模型侧
        //     ReadFile/ListDirectory 的工作区根是 **DataRoot**(<exe>\TestStudio) ⇒ 读不到。
        //     必须插入相对 DataRoot 的路径，另存一份短路径只用于列表显示。
        //   · 数量错：`SkipDirs` 里带了 logs/Temp，产品版本下的 Logs（实测 84 个文件）
        //     是用户资产，被整目录跳过。
        // ② `/skills` 报"无法查询"：`_ = HandleToggleCommandAsync(...)` 丢弃 Task，
        //   内部异常无人观察 ⇒ 界面一片空白；且 IsBusy 时斜杠命令被 `return` 静默丢弃。
        Check("U43 @ 路径以工具工作区根为准＋命令异常可见＋技能可枚举",
            agentVm.Contains("Path.GetRelativePath(dataRoot, full)")
            && agentVm.Contains("relToRoot")
            && agentVm.Contains("public string Display { get; }")
            && !agentVm.Contains("\"obj\", \"bin\", \".git\", \".vs\", \"node_modules\", \"logs\", \"Temp\"")
            && agentVm.Contains("await HandleSlashCommandAsync(text)")
            && agentVm.Contains("命令执行失败")
            // /skills 必须真的列出技能（两棵根 + 与 AgentFactory 同源）
            && agentVm.Contains("EnumerateSkills")
            && agentVm.Contains("SkillTemplates")
            && agentVm.Contains("DefaultSkills")
            // @ 初始列表按一级目录分组限额，否则单目录 png 就把 40 条占满
            && agentVm.Contains("GroupBy(p => p.TopFolder")
            // 双击候选 → 内置编辑器（复用 PendingOpenFile + AiNavigationEvent 通道）
            && agentVm.Contains("OpenFileInEditor")
            && agentVm.Contains("PendingOpenFile")
            && agentVm.Contains("AiNavigationEvent")
            && agentXaml.Contains("FilePicker_MouseDoubleClick")
            // 反向：单击不得再"插入并关闭列表"，否则双击的第二下永远落空
            && !agentXaml.Contains("FilePicker_MouseUp"),
            "插入相对产品版本的短路径＝模型按 DataRoot 解析读不到；跳过 Logs＝数量少一大截；只报开关不列清单＝用户不知道有哪些技能；不分组＝只看到前两个目录的文件");

        // ── U17-U19 滚动单位与思考区：三个严重回归的机器判据 ──────────────
        // 实测依据见 tools/probe-scroll：ScrollUnit 挂在 VirtualizingStackPanel 上**完全无效**
        // （VSP 读的是 ItemsControl 那一份）。条目单位下一条 1800px 的消息在 600px 视口里
        // 最大只能滚 4（条目）⇒ 尾部 1200px 永远看不到；像素单位下可滚 4570px。
        string chatCode = CodeOnly(Read("src/ChatModule/Views/ChatPanel.xaml.cs"));

        Check("U17 像素滚动：ScrollUnit 挂在 ItemsControl 上，不挂 Panel 上",
            xaml.Contains("VirtualizingPanel.ScrollUnit=\"Pixel\"")
            && !xaml.Contains("VirtualizingStackPanel.ScrollUnit")
            && xaml.IndexOf("VirtualizingPanel.ScrollUnit=\"Pixel\"") > xaml.IndexOf("x:Name=\"ChatMessagesPanel\"")
            && xaml.IndexOf("VirtualizingPanel.ScrollUnit=\"Pixel\"") - xaml.IndexOf("x:Name=\"ChatMessagesPanel\"") < 400,
            "挂 Panel 上无效（extent 仍是条目数）⇒ 比视口高的消息尾部永远滚不到，长内容看不全");

        Check("U18 滚轮按像素步进，不再按条目跳",
            chatCode.Contains("WheelPixelPerLine")
            && !chatCode.Contains("ShouldScrollBySingleItem")
            && chatCode.Contains("sv.ScrollableHeight"),
            "条目单位下一次滚 1~3 条，遇到 2000px 的长消息就是视觉上整段跳过去");

        Check("U19 思考区不再有内层 ScrollViewer / 220 硬裁",
            xaml.Contains("Text=\"{Binding Reasoning}\"")
            && !xaml.Contains("AutoScrollToEndBehavior.IsEnabled")
            && !xaml.Contains("MaxHeight=\"220\""),
            "内层滚动区截走滚轮且一格只动约 48px（体感「滚不动」），220px 还让长思考看不全");

        // ── U16 滚动回看：折叠态不重建 FlowDocument ──────────────────────
        // 成因：VirtualizationMode=Recycling 复用容器 ⇒ DataContext 变 ⇒ Markdown 绑定重求值
        // ⇒ Markdig 同步重建 FlowDocument。几条超长消息连着滚，就是肉眼可见的卡顿。
        Check("U16 折叠态走纯文本预览不构建 FlowDocument，且虚拟化缓存加长",
            xaml.Contains("x:Name=\"CollapsedPreview\"")
            && xaml.Contains("Markdown=\"{Binding ExpandedMarkdown}\"")
            && chatItem.Contains("public string ExpandedMarkdown")
            && chatItem.Contains("_isContentExpanded ? _renderedMarkdown : string.Empty")
            && chatItem.Contains("public bool CanExpand")
            && xaml.Contains("VirtualizingStackPanel.CacheLength=\"3\"")
            && xaml.Contains("VirtualizingStackPanel.CacheLengthUnit=\"Page\""),
            "容器复用会重建 FlowDocument（带表格/代码块几十~几百 ms），折叠态必须换轻量预览");

        // ── U20-U21 提问导航：面板可滚 + 两侧同步高亮（2026-11-16 线上反馈） ──
        // 根因不是「忘了写 ScrollViewer」：WM_MOUSEWHEEL 按焦点窗口投递，Popup 从不拿
        // 焦点 ⇒ 滚轮落回主窗口，被指针下方的聊天 ScrollViewer 接手，表现是
        // 「面板纹丝不动、背后的聊天在滚」。所以两条路都要接，并且必须置 Handled。
        Check("U20 悬浮提问面板可滚，且滚轮不漏给背后的聊天区",
            xaml.Contains("x:Name=\"QuestionListScroll\"")
            && xaml.Contains("PreviewMouseWheel=\"QuestionList_PreviewMouseWheel\"")
            && xaml.Contains("PreviewMouseWheel=\"ChatArea_PreviewMouseWheel\"")
            && xaml.Contains("PanningMode=\"VerticalOnly\"")
            && chatCode.Contains("ScrollQuestionListBy(e.Delta)")
            && chatCode.Contains("e.Handled = true"),
            "Popup 不拿焦点 ⇒ 滚轮被聊天区吃掉；不置 Handled 就是「面板不动、背后在滚」");

        Check("U21 悬浮两侧同步高亮：刻度条紫、列表沿用 #2d2d44、同时只亮一条",
            xaml.Contains("Binding=\"{Binding IsNavigatorHighlighted}\"")
            && xaml.Contains("TargetName=\"AnchorTick\"")
            && xaml.Contains("Value=\"#A78BFA\"")
            && xaml.Contains("MouseEnter=\"QuestionAnchor_MouseEnter\"")
            && xaml.Contains("MouseEnter=\"QuestionList_ItemMouseEnter\"")
            && chatCode.Contains("_navigatorHighlightedItem")
            && chatCode.Contains("ClearNavigatorHighlight(null);")
            && chatItem.Contains("public bool IsNavigatorHighlighted"),
            "两侧绑同一批 ChatItem 实例，状态必须只有一个真源；各存一份会出现「一边亮一边灭」");

        // ── U22-U23 成本可观测：turn/request（2026-11-16 P0） ─────────────
        // 前缀缓存按「请求前缀逐字节相同」命中，而是否相同只取决于 instructions /
        // tools / 历史三份的内容与顺序。不落盘就只能靠月底账单反推。
        string middleware = CodeOnly(Read("src/Agent/Middlewares/AgentMiddlewares.cs"));
        string sessionLog = CodeOnly(Read("src/Core/Services/AgentSessionLog.cs"));
        string reqLog = CodeOnly(Read("src/Agent/Middlewares/AgentRequestLog.cs"));

        Check("U22 每次模型请求落一条 turn/request（含三段指纹与 token）",
            sessionLog.Contains("AgentLogKind.Request")
            && sessionLog.Contains("RecordRequest(")
            && middleware.Contains("TryMeasureRequest(")
            && middleware.Contains("AgentRequestLog.Observe(")
            && reqLog.Contains("InstrHash = shape.InstructionsHash")
            && reqLog.Contains("ToolSchemaHash = shape.ToolSchemaHash")
            && reqLog.Contains("MsgHash = shape.MessageHash")
            && agentService.Contains("AgentRequestLog.Begin(SessionId, _currentRunId)"),
            "没有它，「这一轮为什么没命中缓存」只能靠账单反推");

        Check("U23 请求快照四个形状不变式：可空字段 / 只 Chat / 一次物化 / 作用域隔离",
            sessionLog.Contains("public int? Seq")
            && sessionLog.Contains("public string? InstrHash")
            && sessionLog.Contains("public bool? CacheReported")
            && reqLog.Contains("string.Equals(tag, \"Chat\"")
            && reqLog.Contains("Interlocked.Increment(ref scope.Seq)")
            && reqLog.Contains("SessionId = string.IsNullOrWhiteSpace(sessionId) ? null : sessionId")
            && middleware.Contains("messages as IReadOnlyList<MEAI.ChatMessage> ?? messages.ToList()")
            && middleware.Contains("GetResponseAsync(list, options, ct)")
            && middleware.Contains("GetStreamingResponseAsync(list, options, ct)"),
            "字段不可空会让既有行凭空多字段；子 Agent 不换空作用域就会把请求记进父会话；" +
            "量完成后再枚举原序列，等于把「只能枚举一次」的序列喂成空");

        // ── U24-U25 崩溃恢复与历史真源（2026-11-16） ──────────────────────
        // U24：副作用账本 —— 恢复时按工具语义给不同纪律；一句话糊住就会被模型读成「再调一次」。
        // U25：会话树 —— 数据一直是对的（msgId/parentId），错的是「按行序读」这个读法。
        string effectLedger = CodeOnly(Read("src/Agent/Middlewares/ToolEffectLedger.cs"));
        string recovery = CodeOnly(Read("src/Agent/Middlewares/ToolCallRecovery.cs"));

        Check("U24 崩溃恢复按副作用分类给纪律（只读可重试 / 有副作用别重放）",
            effectLedger.Contains("ToolEffect.SideEffect")
            && effectLedger.Contains("TOOL_SIDE_EFFECT_INTERRUPTED")
            && effectLedger.Contains("不要盲目重放")
            && effectLedger.Contains("TOOL_READONLY_INTERRUPTED")
            && effectLedger.Contains("ReadOnlyCallCache.IsMutating(")
            && sessionLog.Contains("Func<string?, ToolOutcomeAdvice>? advise")
            && recovery.Contains("Pending[call.CallId] = ")
            && agentService.Contains("Middlewares.ToolEffectLedger.Advise"),
            "统一措辞「状态未知」会被模型当成「那就再调一次」⇒ 副作用做两遍");

        Check("U25 历史按 ParentId 的路径读，且游标可切换（分叉的地基）",
            sessionLog.Contains("AgentLogKind.Leaf")
            && sessionLog.Contains("public static List<AgentMessageRecord> ReadPath(")
            && sessionLog.Contains("AdvanceToTip(")
            && sessionLog.Contains("LastMessageIdByPath[path] = leafId")
            && sessionLog.Contains("public static int ForkToNewSession(")
            && Read("src/Agent/Providers/VectorChatHistoryProvider.cs").Contains("AgentSessionLog.ReadPath(sessionId)"),
            "按行序读会在分叉后把两条分支拼成一段不存在的对话");

        // ── U26-U28 记账与观测层（2026-11-16，借鉴清单 1 / 2 / 5 / 3）──────
        // U26：摘要落盘 —— 进程内记忆一重启就空，同一份历史会再跑一次摘要（一次完整 LLM 调用）。
        // U27：审批落日志 —— 「用户当时批的是哪个调用、理由是什么、犹豫多久」事后必须答得出。
        // U28：按账单计价 —— 只有 token 数量回答不了「这次委派值不值」，而输入/输出单价差 4 倍。
        string memoCache = CodeOnly(Read("src/Agent/Providers/CompactionMemoCache.cs"));
        string pricing = CodeOnly(Read("src/Agent/Middlewares/ModelPricing.cs"));
        string meter = CodeOnly(Read("src/Agent/Middlewares/TokenMeter.cs"));

        Check("U26 摘要落盘成 compact/end，且回灌不绕过安全闸门",
            sessionLog.Contains("AgentLogKind.Compacted")
            && sessionLog.Contains("public static void RecordCompaction(")
            && sessionLog.Contains("public static AgentTurnRecord? ReadLastCompaction(")
            && memoCache.Contains("internal bool Restore(")
            && history.Contains("EnsureMemoSeeded(")
            && history.Contains("PersistIfCompacted(")
            && history.Contains("DidChange(input, result)")
            && history.Contains("_compactionMemo.Restore(")
            && history.Contains("_compactionMemo.TryReuse("),
            "只记「真的压过」的那一次（一轮 N 次请求都记＝刷垃圾）；回灌仍要过同一套指纹闸门，"
            + "否则等于给复用开后门——历史被裁过就会拿旧摘要盖住新内容");

        Check("U27 审批请求与决定分两条落日志，且只存参数摘要",
            sessionLog.Contains("AgentLogKind.Approval")
            && sessionLog.Contains("public static void RecordApproval(")
            && sessionLog.Contains("public static List<AgentTurnRecord> ReadApprovals(")
            && agentService.Contains("RecordApprovalRequest(call, level, argsJson)")
            // ★ 2026-11-29：决定记录加了 nonce 参数（审批绑定），锚点改前缀不删约束。
            && agentService.Contains("RecordApprovalDecision(call, decision, started, binding.Nonce)")
            && agentService.Contains("ArgsHash = Middlewares.AgentRequestLog.Hash16(argsJson)")
            // ★ 2026-11-29:两阶段分类器让 DecideByPolicy 改 async 并更名,断言改指向不删.
            && agentService.IndexOf("RecordApprovalRequest(call", StringComparison.Ordinal)
               < agentService.IndexOf("DecideByPolicyAsync(req, call", StringComparison.Ordinal),
            "合成一条时决定是后写的，写坏会把请求一起带走；参数只存摘要——审批参数常含路径与凭据，"
            + "而日志会被用户整目录打包反馈");

        Check("U28 费用按微元整数累计，且缓存折扣不进主口径",
            pricing.Contains("public long Micros(")
            && pricing.Contains("public long CacheDiscountMicros(")
            && pricing.Contains("IsKnown")
            && meter.Contains("ModelPricing.For(model)")
            && meter.Contains("box.CostMicros += price.Micros(inputTokens, outputTokens)")
            && meter.Contains("box.CacheDiscountMicros += price.CacheDiscountMicros(")
            && reqLog.Contains("CostMicros = costMicros"),
            "double 累加几十次请求会末位漂移，对账时说不清是计价错还是浮点错；"
            + "端点自报 cached 与官方账单对不上（实测 13,824 vs 0），拿它折省钱会得到与账单打架的数");

        Check("U29 压缩相位闸门：同一 run 内管线只跑一次",
            reqLog.Contains("public static string? CurrentRunId")
            && history.Contains("Middlewares.AgentRequestLog.CurrentRunId")
            && history.Contains("string.Equals(_compactedRunId, runId, StringComparison.Ordinal)")
            && history.Contains("TrimToBudget("),
            "AppendOnly 分支会把合并结果回锅再跑一遍管线，一轮 N 次请求就 N 次；"
            + "敢跳过语义压缩的前提是 TrimToBudget 已把输入裁到字符预算内——只影响省多少，不影响装不装得下");

        // ── U44 第一组借鉴落地：Goal 接线 / 批次 checkpoint / 未完成工具不重放 ──────
        // ① Goal：项目已有 AgentGoalStore + GoalTools（乐观锁/预算/熔断），控制台此前
        //    /plan 只是塞提示词、Goal 落盘目录空的。修法＝复用现成内核而非重写。
        // ② 批次 checkpoint：从"每轮 finally 整份 Export"改为工具结果后去抖落盘，
        //    避免每条 Result 都写全量 JSON（O(n²)），也避免崩溃时整批结果丢失。
        // ③ 未完成工具：恢复时把「有 FunctionCall 无 FunctionResult」合成错误行，
        //    明确 NOT replayed —— 副作用可能已发生，重放等于做两遍。
        string goalStore = Read("src/Core/Services/AgentGoalStore.cs");
        Check("U44 Goal 接线＋批次 checkpoint＋未完成工具不重放",
            goalStore.Contains("TryConsumeRound")
            && goalStore.Contains("expectedRevision")
            // 多会话后 Goal key 必须跟随当前会话（U46），不能写死 ConsoleAgentKey
            && agentVm.Contains("AgentGoalStore.Save(CurrentSessionId, goal)")
            && agentVm.Contains("case \"/goal\":")
            && agentVm.Contains("GoalSummary")
            && !agentVm.Contains("请先给出执行计划（步骤、涉及文件、风险点）")
            // /clear 保留目标：清聊天不等于放弃任务
            && agentVm.Contains("/clear 清会话但**保留 Goal**")
            // 批次 checkpoint（去抖 + 在 Result 阶段触发）
            && agentVm.Contains("ScheduleCheckpoint(agent)")
            && agentVm.Contains("Task.Delay(150, token)")
            && agentVm.Contains("_checkpointDebounce?.Cancel()")
            // 未完成工具：AgentService 按结构化 CallId 检测并合成，不靠 UI 文本猜
            && Read("src/Agent/Services/AgentService.cs").Contains("issuedCalls")
            && Read("src/Agent/Services/AgentService.cs").Contains("completedCalls.Contains(callId)")
            && Read("src/Agent/Services/AgentService.cs").Contains("此调用未被重放"),
            "Goal 已存在却只塞提示词＝预算熔断永不触发；每条工具结果全量落盘＝O(n²)；恢复时重放悬空调用＝副作用做两遍");

        // ── U45 第二组借鉴落地：工具参数呈现规则 + @ 模糊搜索 ──────────────────
        // ① zagent 参数规则：第一个裸写、其余带名、空值不显示、块参数另放折叠区；
        //    摘要字符串做不到这些，所以 trace 带结构化 Args（脱敏在 AgentService）。
        // ② gemini-cli 的 @ 用 fzf：子串 Contains 对缩写/跳字无效；子序列+打分才行。
        //    索引中/无匹配要显示状态，不能静默关闭（旧版第一次敲 @ 像没反应）。
        Check("U45 工具参数呈现规则＋@ 模糊搜索与状态反馈",
            Read("src/Core/Models/AgentToolCallTrace.cs").Contains("IReadOnlyList<KeyValuePair<string, string>>? Args")
            && Read("src/Agent/Services/AgentService.cs").Contains("Args = fc.Arguments")
            && agentVm.Contains("FormatToolCall(t)")
            && agentVm.Contains("IsBlockArg(v)")
            && agentVm.Contains("JoinToolDetail")
            // 不能再用压平的 ArgsSummary 拼调用行
            && !agentVm.Contains("$" + "\"▶ {t.ToolName}({t.ArgsSummary})\"")
            // @ 模糊搜索
            && agentVm.Contains("FuzzyScore(p.Display, query)")
            && agentVm.Contains("score += 8")            // 连续匹配加权
            && agentVm.Contains("return score - path.Length / 20")
            && !agentVm.Contains("p.Display.Contains(query, StringComparison.OrdinalIgnoreCase)")
            // 状态反馈
            && agentVm.Contains("正在建立文件索引")
            && agentVm.Contains("无匹配（已索引")
            && agentXaml.Contains("Text=\"{Binding FilePickerHint}\""),
            "参数压成 key:value 一团看不出调用意图；@ 只用 Contains 输缩写搜不到；索引中静默关闭＝用户以为功能坏了");

        // ── U46 第三组落地：多会话 + /compact 接现成压缩 ────────────────────────
        // ① 多会话：SessionStore 与聊天面板共用索引，不能直接用（会污染聊天列表）⇒
        //    复用 SessionHeader 数据结构 + 独立索引文件；Agent 实例 key 不变，
        //    sessionIdProvider 延迟取 currentSessionId（不重建 Agent）；Goal 跟随会话。
        // ② /compact：压缩本来就在历史读取侧跑（VectorChatHistoryProvider.CompactAsync），
        //    塞提示词是假压缩 ⇒ Export→Import（强制重建 session）→LoadHistory（跑现成管线）。
        Check("U46 多会话隔离＋/compact 接现成压缩管线",
            agentVm.Contains("agent-console-sessions.json")
            && agentVm.Contains("ObservableCollection<SessionHeader> Sessions")
            && agentVm.Contains("sessionIdProvider: () => CurrentSessionId")
            && agentVm.Contains("case \"/sessions\":")
            && agentVm.Contains("case \"/resume\":")
            && agentVm.Contains("SwitchSessionAsync")
            && agentVm.Contains("NewSessionAsync")
            // 不与聊天面板共用索引
            && !agentVm.Contains("_sessionStore.GetAllSessions")
            // /compact 真动作：Export→Import→LoadHistory，不再塞提示词
            && agentVm.Contains("CompactCurrentSessionAsync")
            && agentVm.Contains("await agent.ImportSessionAsync(state!)")
            && agentVm.Contains("await agent.LoadHistoryAsync(key!)")
            && !agentVm.Contains("请把以上对话压缩成要点摘要")
            && agentXaml.Contains("CurrentSessionTitle"),
            "会话索引共用会污染聊天面板；sessionIdProvider 写死＝多会话共享 Goal/记忆；/compact 塞提示词＝假压缩");

        // ── U47 三个小件：继续生成 / 复制回答 / 命令补全 ────────────────────────
        // ① 继续生成复用 AgentRunOutcome.CanContinue：截断且没跑过工具才给按钮
        //    （跑过工具再续＝把同一动作做两遍）。
        // ② /copy 与 Ctrl+Shift+C 复制最近 AI 回答，剪贴板失败要给提示。
        // ③ 输入 / 弹命令候选，与 @ 互斥，↑↓/Enter/Tab/双击补全（不执行，可加参数）。
        Check("U47 继续生成＋复制回答＋命令补全",
            agentVm.Contains("CanContinue = o.CanContinue && o.ToolCallCount == 0")
            && agentVm.Contains("ContinueCommand = new DelegateCommand")
            && agentVm.Contains("InputText = \"继续\"")
            && agentVm.Contains("CopyLastCommand = new DelegateCommand")
            && agentVm.Contains("Clipboard.SetText(content)")
            && agentVm.Contains("case \"/copy\":")
            && agentVm.Contains("AllCommands")
            && agentVm.Contains("RefreshCommandSuggestions()")
            && agentVm.Contains("ApplySelectedCommand")
            && agentVm.Contains("text.TrimStart().StartsWith('/') && slash > at")
            && agentXaml.Contains("CommandSuggestions")
            && agentXaml.Contains("IsCommandPickerOpen")
            && agentCode.Contains("vm.IsCommandPickerOpen"),
            "截断后无继续入口＝用户只能重问；复制需手选文本；命令补全会把 / 当提问发出去");

        // ── U48 A 组：Ctrl+R 历史 / Tab 排队 / diff 预览 ────────────────────────
        // ① 输入历史：独立 JSONL（按会话隔离），提交时记、Esc/停止不记；Ctrl+R 搜索框。
        // ② Tab 排队：复用 QueuedMessage，回答中 Tab 入队、轮末自动发、Esc 停止清队列。
        // ③ diff 预览：unified diff 转 ├ 行号 │ +/− 文本，60 行上限，不新建 diff 控件。
        Check("U48 历史搜索＋Tab 排队＋diff 预览",
            agentVm.Contains("agent-console-history-")
            && agentVm.Contains("RecordInputHistory(text)")
            && agentVm.Contains("OpenHistorySearch")
            && agentVm.Contains("ApplySelectedHistory")
            && agentCode.Contains("Key.R && Keyboard.Modifiers.HasFlag(ModifierKeys.Control)")
            && agentXaml.Contains("HistoryQuery_PreviewKeyDown")
            // Tab 排队
            && agentVm.Contains("ObservableCollection<QueuedMessage> MessageQueue")
            && agentVm.Contains("QueueCurrentInput")
            && agentVm.Contains("MessageQueue.Clear()")
            && agentCode.Contains("e.Key == Key.Tab && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) && vm.IsBusy")
            && agentXaml.Contains("QueuedHeaderText")
            // diff 预览
            && agentVm.Contains("LooksLikeUnifiedDiff")
            && agentVm.Contains("RenderDiffPreview")
            && agentVm.Contains("\"@@\"")
            && agentVm.Contains("MaxLines = 60"),
            "历史不可搜＝重复输入老问题；Tab 静默＝排队没反馈；diff 挤成一坨＝改了什么看不清");

        // ── U49 B 组：子代理 UI / 附件 / Hooks ──────────────────────────────
        // ① 子代理：订阅现成三事件（不重造内核），活动行+进度+完成通知，按会话过滤。
        // ② 附件：Core+Tools 现成类拼 prompt，图片走 imagePaths，GLM 降级，发送后清空。
        // ③ Hooks：配置驱动 shell 命令，5 挂点，UTF-8 双端+超时 Kill，fail-safe 不阻断对话。
        Check("U49 子代理 UI＋附件图片＋Hooks 五挂点",
            // 子代理：三个现成事件订阅 + 活动行/进度/完成
            agentVm.Contains("_ea.GetEvent<SubAgentActivityEvent>().Subscribe(OnSubAgentActivity")
            && agentVm.Contains("_ea.GetEvent<SubAgentProgressEvent>().Subscribe(OnSubAgentProgress")
            && agentVm.Contains("_ea.GetEvent<SubAgentTaskCompletedEvent>().Subscribe(OnSubAgentTaskCompleted")
            && agentVm.Contains("_subAgentActivityItem.Content")
            && agentVm.Contains("SubAgentTasks.Insert(0, item)")
            && agentVm.Contains("isCurrentSession")
            && agentVm.Contains("case \"/subagents\"")
            // 附件：Core 现成类 + imagePaths + GLM 降级 + 发送后清空
            && agentVm.Contains("ChatAttachment.IsImageFile(file.FilePath)")
            && agentVm.Contains("Tools.Services.SosTextExtractor.Extract")
            && agentVm.Contains("IsActiveModelGlm()")
            && agentVm.Contains("imagePaths: imagePaths.Count > 0 ? imagePaths : null")
            && agentVm.Contains("UploadedFiles.Clear()")
            && agentXaml.Contains("{Binding UploadFileCommand}")
            && agentXaml.Contains("Data.RemoveFileCommand")
            // Hooks：引擎 + 5 挂点 + fail-safe
            && agentVm.Contains("Core.Services.AgentHookEngine _hookEngine")
            && agentVm.Contains("FireHook(\"UserPromptSubmit\"")
            && agentVm.Contains("FireHook(\"PreToolUse\"")
            && agentVm.Contains("FireHook(\"PostToolUse\"")
            && agentVm.Contains("FireHook(\"Stop\"")
            && agentVm.Contains("FireHook(\"SessionStart\"")
            && agentVm.Contains("case \"/hooks\"")
            && Exists("src/Core/Services/AgentHookEngine.cs")
            && Read("src/Core/Services/AgentHookEngine.cs").Contains("Kill(entireProcessTree: true)")
            && Read("src/Core/Services/AgentHookEngine.cs").Contains(" SupportedEvents =")
            && Read("src/Core/Services/AgentHookEngine.cs").Contains("StandardOutputEncoding = Encoding.UTF8"),
            "子代理干活无署名＝看着像卡死；附件静默丢弃＝AI 只见文件名；Hook 无 fail-safe＝写错命令就卡死对话");

        // ── U50 P1 守卫：运行中不串写/不误切换/数据根一致 ────────────────────
        string logMgr = CodeOnly(Read("src/Core/Helpers/AppLogFiles.cs"));
        Check("U50 运行中守卫＋数据根跟随（P1-5/13/16/17）",
            // P1-5：审批模式切换前置拒绝（先判 IsSending 再动状态/配置）
            vm.Contains("任务进行中，请先停止或等待完成后再切换审批模式")
            // P1-16：进入发送即置忙 + 代次守卫 finally
            && agentVm.Contains("var mySeq = ++_runSeq")
            && agentVm.Contains("if (mySeq == _runSeq)")
            // P1-17：忙碌时拒绝 skills/mcp 切换
            && agentVm.Contains("无法切换（会重建 Agent 并打断本轮）")
            // P1-13：日志目录跟随 DataRoot
            && logMgr.Contains("Path.Combine(Core.Services.DataRoot.Resolve(), \"logs\")"),
            "运行中切审批模式＝界面 Default 实际 Auto 免批；运行中切 skills＝替换在途 Agent；" +
            "日志不跟随数据根＝备份不全/审计割裂");

        // ── U51 P1 第二批：运行中会话/重建/删除 守卫 ──────────────────────────
        string hostedCode = CodeOnly(Read("src/Agent/Services/HostedAgentService.cs"));
        Check("U51 运行中会话/重建/删除守卫（P1-4/7/11/14）",
            // P1-4：切/新建/删/清空会话前置拒绝
            vm.Contains("请先停止或等待完成后再切换会话")
            && vm.Contains("请先停止或等待完成后再新建会话")
            // P1-11：运行中重建只登记 pending，run 结束补做
            && vm.Contains("_rebuildPendingOnIdle = true")
            && vm.Contains("RebuildAgent(\"空闲补重建")
            // P1-7：构造中的实例不可淘汰
            && hostedCode.Contains("kv.Value.Agent.IsValueCreated")
            // P1-14：删除前查 active
            && Read("src/Agent/Web/AgentWebHost.cs").Contains("hosted.IsActive(normalized)"),
            "运行中切会话＝本轮回复串写/丢失；运行中重建＝旧 run 存新 Agent 空状态；" +
            "构造期淘汰＝返回失联实例；删运行中会话＝释放在途 Agent 与资源仲裁");

        // ── U52 P1 第三批：补全不劫持 / 同 key 单流 / 远程取消贯穿 ─────────────
        string builtinCode = CodeOnly(Read("src/Agent/Tools/BuiltinTools.cs"));
        Check("U52 补全不劫持＋同key单流＋远程取消贯穿（P1-6/8/9）",
            // P1-6：运行中不做内联补全（守卫返回空完成结果，不碰 _cts/_chatAgent）
            vm.Contains("Suggestion = \"\", IsStream = false, IsDone = true")
            // P1-8：同 key 流式抢占（TryBeginActive）后才 AttachSink
            && Read("src/Agent/Web/AgentWebHost.cs").Contains("if (!hosted.TryBeginActive(key))")
            && hostedCode.Contains("TryMarkActive")
            // P1-9：远程执行/停止贯穿 ct（不再 CancellationToken.None）
            && builtinCode.Contains("await remote.SendAsync(request, ct)")
            && !builtinCode.Contains("remote.SendAsync(request, CancellationToken.None)")
            && builtinCode.Contains("RunOnRemoteAsync(remote, caseNames, unattended, waitSeconds, ct)"),
            "运行中补全＝取消并劫持本轮；同 key 双流＝覆盖审批出口；远程取消不贯穿＝停止后仍在跑");

        // ── U53 P1 第四批：配额续租 / 历史 DB key 稳定 ──────────────────────
        string quotaCode = CodeOnly(Read("src/Agent/Web/QuotaStore.cs"));
        string webHostRaw = Read("src/Agent/Web/AgentWebHost.cs");
        Check("U53 配额续租＋历史DB key稳定（P1-10/12）",
            // P1-10：租约心跳（长任务不被当死租约回收）
            quotaCode.Contains("void Touch(string leaseId)")
            && webHostRaw.Contains("StartLeaseHeartbeat(lease)")
            // P1-12：Web 传稳定历史 DB key
            && Read("src/Agent/Services/AgentFactory.cs").Contains("stateInitializer: stableHistoryDbKey is null")
            && webHostRaw.Contains("stableHistoryDbKey: key"),
            "长任务>30min＝租约被当死租约回收、配额可绕过；DB key 漂移＝前端有历史、模型已失忆");

        // ── U54 审批持久化绑定（nonce/expires/owner，借鉴 scribe 准入快照）──────────
        string svcCode = CodeOnly(Read("src/Agent/Services/AgentService.cs"));
        string logModel = CodeOnly(Read("src/Core/Services/AgentSessionLog.cs"));
        Check("U54 审批绑定 owner/nonce/expires＋过期失效",
            logModel.Contains("public string? Owner { get; set; }")
            && logModel.Contains("public string? Nonce { get; set; }")
            && logModel.Contains("public DateTimeOffset? ExpiresAt { get; set; }")
            && svcCode.Contains("var binding = RecordApprovalRequest(")
            && svcCode.Contains("DateTimeOffset.Now > binding.ExpiresAt")
            && svcCode.Contains("RecordApprovalDecision(call, decision, started, binding.Nonce)"),
            "审批不绑定 owner/nonce/过期＝跨用户/重放/超时后仍可能放行（TOCTOU 窗口）");

        // ── U55 源探索子预算（List/Grep/Read 分类上限 + 超预算早停）──────────────
        string budgetCode = CodeOnly(Read("src/Agent/Middlewares/RunBudgetGuard.cs"));
        Check("U55 源探索子预算＋超预算早停（MAF §5.4）",
            budgetCode.Contains("int MaxSourceOps")
            && budgetCode.Contains("int MaxSourceChars")
            && budgetCode.Contains("private static bool IsSourceExploration(")
            && budgetCode.Contains("\"ListDirectory\"")
            && budgetCode.Contains("RecordSourceResult(")
            && budgetCode.Contains("探索预算已耗尽"),
            "无源探索子预算＝模型反复换关键词/逐目录列无限烧 token，边际收益归零也看不出来");

        // ── U56 诊断包 + 日志容量 + OTel 补强 + provider 锁步（MAF §4.4/§5.6/§5.7）──
        var diagFile = Path.Combine(root, "src/Core/Diagnostics/DiagnosticsBundle.cs");
        string diagCode = File.Exists(diagFile) ? CodeOnly(File.ReadAllText(diagFile)) : "";
        string logFilesCode = CodeOnly(Read("src/Core/Helpers/AppLogFiles.cs"));
        string traceCode = CodeOnly(Read("src/Core/Observability/TurnTrace.cs"));
        string otlpCode = CodeOnly(Read("src/Core/Observability/OtlpExporter.cs"));
        var lockstepFile = Path.Combine(root, "src/ChatModule/tools/verify-provider-lockstep/Program.cs");
        string lockstepCode = File.Exists(lockstepFile) ? CodeOnly(File.ReadAllText(lockstepFile)) : "";

        Check("U56a 诊断包：凭据无条件脱敏 + 数据库/正文不进包（MAF §4.4）",
            diagCode.Length > 0
            && diagCode.Contains("public static string Scrub(")
            // 脱敏不能有开关：没有 Enabled 判断，注释里也不该出现（CodeOnly 已剥注释）
            && !diagCode.Contains("if (!Enabled")
            && diagCode.Contains("messages.jsonl")
            && diagCode.Contains("*.db")
            && diagCode.Contains("ZipArchiveMode.Create")
            && diagCode.Contains("intentionally_kept"),
            "诊断包漏打码＝永久泄露；把 db/正文塞进包＝把用户全部聊天发出去；" +
            "清单不写排除项＝下一个人会顺手加回来");

        Check("U56b 日志容量：保留天数 + 总量预算（MAF §4.4）",
            logFilesCode.Contains("public const int RetentionDays")
            && logFilesCode.Contains("public const long MaxTotalBytes")
            && logFilesCode.Contains("public static void EnforceRetention()")
            && logFilesCode.Contains("TrimTargetRatio"),
            "只归档不清理＝跑几个月把磁盘吃满，且用户完全看不到");

        Check("U56c OTel 补强：traceparent + 采样确定性 + 标签白名单（MAF §5.6）",
            traceCode.Contains("NewTraceparent(")
            && traceCode.Contains("TryParseTraceparent(")
            && traceCode.Contains("public static class TraceAttributes")
            && traceCode.Contains("Ambient.Value is null && !opt.Sampled(")
            && otlpCode.Contains("public bool Sampled(string? traceId)")
            && otlpCode.Contains("service.instance.id")
            && otlpCode.Contains("deployment.environment")            // 出口最后一道闸：白名单过滤必须发生在 SpanJson 里
            && otlpCode.Contains("TraceAttributes.IsAllowed(kv.Key)"),
            "采样不确定＝父子 span 断链；无白名单＝用户输入/完整参数被写进 span；" +
            "无 instance.id＝多实例混在一起分不清谁在发疯");

        Check("U56d provider 锁步 smoke：六条路径 + 版本矩阵（MAF §5.7）",
            lockstepCode.Length > 0
            && lockstepCode.Contains("AsBuilder()")
            && lockstepCode.Contains("RunStreamingAsync")
            && lockstepCode.Contains("FunctionCallContent(")
            && lockstepCode.Contains("ApprovalRequiredAIFunction(")
            && lockstepCode.Contains("SerializeSessionAsync")
            && lockstepCode.Contains("DeserializeSessionAsync")
            && lockstepCode.Contains("Major("),
            "锁步门禁缺失＝升级后只会在用户踩到的那条路径上炸（编译期全绿）；" +
            "审批包装/session 序列化不验证＝危险工具免审批、重启丢历史");

        // ── U57 Workflow checkpoint + pending approval 持久化（MAF §4.2 / §7 P1）──
        string wfCode = CodeOnly(Read("src/Agent/Workflow/GenerationWorkflow.cs"));
        var journalFile = Path.Combine(root, "src/Agent/Workflow/WorkflowCheckpointJournal.cs");
        string journalCode = File.Exists(journalFile) ? CodeOnly(File.ReadAllText(journalFile)) : "";

        Check("U57 Workflow checkpoint：可序列化输入 + 恢复 + 审批状态落账（MAF §4.2）",
            wfCode.Contains("public sealed record GenerationInput")
            && wfCode.Contains("GenerationInput.From(")
            && wfCode.Contains("ResumeStreamingAsync(")
            && wfCode.Contains("GetLatestCheckpointAsync(")
            && wfCode.Contains("FileSystemJsonCheckpointStore")
            // manager 必须按目录缓存：store 独占加锁，每次 new 会让并发的第二个 workflow 直接失败
            && wfCode.Contains("ManagerCache")
            && wfCode.Contains("ManagerCache.GetOrAdd(")
            // 等审批时状态要落账，否则重启后没人知道该恢复哪一条
            && wfCode.Contains("WorkflowCheckpointEntry.StatusWaitingApproval")
            && journalCode.Length > 0
            && journalCode.Contains("ListResumable(")
            && journalCode.Contains("HadValidator")
            && journalCode.Contains("File.Move(temp, path, overwrite: true)"),
            "输入含 delegate＝checkpoint 序列化失败或静默丢校验器；每次 new manager＝并发的第二个 workflow 报" +
            "\"store 被另一个进程占用\"；不记审批状态＝重启后无法把任务捞出来；账本非原子写＝半截 JSON 让任务凭空消失");

        // ── U58 run 注册表（durable run 的读侧）+ 断线增量（MAF §4.2）──────────
        string runRegCode = CodeOnly(Read("src/Core/Services/RunRegistry.cs"));
        string webCode = CodeOnly(Read("src/Agent/Web/AgentWebHost.cs"));

        Check("U58 run 注册表从事件日志推导 + 断线按序号补事件（MAF §4.2）",
            runRegCode.Contains("public static IReadOnlyList<RunSummary> List(")
            && runRegCode.Contains("public static IReadOnlyList<AgentTurnRecord> ReadEventsSince(")
            && runRegCode.Contains("RunStatus.Interrupted")
            && runRegCode.Contains("WindowTruncated")
            // 不新写账本：必须读 AgentSessionLog，而不是自建第二真相
            && runRegCode.Contains("AgentSessionLog.ReadEvents(")
            && webCode.Contains("\"/v1/runs\"")
            && webCode.Contains("/v1/sessions/{key}/events")
            && webCode.Contains("\"/v1/runs/resumable\"")
            // 端点必须做归属校验，否则个人身份模式下能看别人的 run
            && webCode.Contains("sessionUsers.TryGetValue("),
            "run 状态自建账本＝第二真相，两边不一致时无人可信；" +
            "\"有 start 无 end\"不标 interrupted＝任务悄悄没跑完永远发现不了；" +
            "断线端点不校验归属＝能看别人的会话在跑什么");

        // ── U59 P2 五条：长期运行 / 停机 / 并发才会炸的状态债 ──────────────────
        string hostProg = CodeOnly(Read("src/AgentHost/Program.cs"));
        string hostSyncCtx = CodeOnly(Read("src/AgentHost/HostSynchronizationContext.cs"));
        string p2Quota = CodeOnly(Read("src/Agent/Web/UserQuotaTracker.cs"));
        string p2Hosted = CodeOnly(Read("src/Agent/Services/HostedAgentService.cs"));

        Check("U59a 停机等待异步释放并排空日志（P2-19）",
            hostProg.Contains("await hosted.DisposeAllAsync()")
            && hostProg.Contains("AppLogFiles.FlushAll()")
            && p2Hosted.Contains("public async Task DisposeAllAsync()")
            && p2Hosted.Contains("_releaseTasks.Enqueue(task)"),
            "fire-and-forget ⇒ SCM 停服务时最后一批 Dispose 与日志被掐断（MCP/HttpClient/临时目录不关）");

        Check("U59b UI 泵同步投递有上限、停机不释放仍在跑的队列（P2-20）",
            hostSyncCtx.Contains("done.Wait(SendTimeout)")
            && hostSyncCtx.Contains("if (!_thread.Join(TimeSpan.FromSeconds(2))) return;"),
            "无上限 Wait ⇒ 回调卡住时调用线程永久阻塞且无日志；Join 超时后仍 Dispose 队列 ⇒ 泵线程访问已释放对象");

        Check("U59c 会话 owner 原子绑定（P2-25）",
            webCode.Contains("var bound = sessionUsers.GetOrAdd(key, chatUser)")
            && !webCode.Contains("sessionUsers[key] = chatUser"),
            "先检查再赋值 ⇒ 两个用户并发首用同一 key 都能通过，共享 Agent/历史/模型 Key（配额各记各的）");

        Check("U59d 配额结算失败可退不可挂（P2-26）",
            p2Quota.Contains("store.Settle(_leaseId, Math.Max(0, inputTokens)")
            && p2Quota.Contains("PendingSettlements")
            && webCode.Contains("hosted.SetActive(key, false);"),
            "先置 done 再 Settle ⇒ 结算失败既不能重试、预留又永远挂着；清理被异常带走 ⇒ 会话永久 active");

        Check("U59e Stop 不再提前清忙碌（P2-32）",
            vm.Contains("_sendGeneration")
            && vm.Contains("myGen == Volatile.Read(ref _sendGeneration)")
            && vm.Contains("⏹ 正在停止本轮"),
            "取消不等于结束：Stop 立刻清 IsSending ⇒ 旧 run 的 finally 会清掉新 run 的状态，同会话两条流");

        // ── U60 durable inbox + live 评测执行器（MAF §4.2 / §4.5）─────────────
        string inboxCode = CodeOnly(Read("src/Core/Services/PendingQueueStore.cs"));
        string liveEvalCode = File.Exists(Path.Combine(root, "src/Agent/Eval/LiveEvalExecutor.cs"))
            ? CodeOnly(File.ReadAllText(Path.Combine(root, "src/Agent/Eval/LiveEvalExecutor.cs")))
            : "";

        Check("U60a 待发送队列按会话落盘（durable inbox）",
            inboxCode.Contains("public static void Save(")
            && inboxCode.Contains("public static IReadOnlyList<PendingMessage> Load(")
            && inboxCode.Contains("AtomicFile.WriteAllText(")
            // 空队列要删文件，否则"哪些会话还在排队"看不出来
            && inboxCode.Contains("if (File.Exists(path)) File.Delete(path);")
            && vm.Contains("PersistQueuedMessages()")
            && vm.Contains("RestoreQueuedMessages()"),
            "队列只在内存 ⇒ 关一次程序/切一次会话，用户排的消息静默消失（且他只会以为自己没排上）");

        Check("U60c 待发送队列按条目增量落盘（跨进程不互相覆盖）",
            // 整份快照 + 原子替换 = 后写的赢：桌面端与 Web 宿主共用数据根时，
            // 一方刚排的条目会被另一方的快照静默抹掉。
            inboxCode.Contains("public static void Sync(")
            && inboxCode.Contains("public static bool Append(")
            && inboxCode.Contains("public static bool Remove(")
            // 读-改-写整段在跨进程互斥里（只靠"原子替换"挡不住两个写者同时读 r3 都写 r4）
            && inboxCode.Contains("VersionedFile.Acquire(")
            && inboxCode.Contains("doc.Revision += 1")
            // 删除只作用于"本进程上次确实见过"的 id，否则会删掉别的进程刚排的条目
            && inboxCode.Contains("known.Contains(i.Id) && !mineIds.Contains(i.Id)")
            // 恢复期间挂起落盘：先删再建的窗口里别的进程会读到空队列
            && vm.Contains("_restoringQueue")
            && vm.Contains("new QueuedMessage(item.Id)"),
            "整份覆盖 ⇒ 两个进程各排一条、最后只剩一条（用户以为没排上，其实是被对方删了）；" +
            "恢复时不沿用原 id ⇒ 每切一次会话队列翻倍");

        Check("U60b live 评测执行器：用真实 Agent 产 EvalTrace（不自己建 Agent）",
            liveEvalCode.Contains("public static Func<EvalCase, int, CancellationToken, Task<EvalTrace>> Create(")
            && liveEvalCode.Contains("onToolCall: t =>")
            && liveEvalCode.Contains("t.Phase != AgentToolCallPhase.Call")
            && liveEvalCode.Contains("cts.CancelAfter(PerCaseTimeout)")
            // 装配边界：执行器只接收"已建好的实例"，不自己 new AgentFactory
            && !liveEvalCode.Contains("new AgentFactory")
            && liveEvalCode.Contains("trace.Answered"),
            "自己建 Agent ⇒ 评测跑在与线上不同的装配上（白名单/配额/审批都可能不同）；" +
            "不记 Call 阶段 ⇒ 工具被重复计入，成功率判定被放大。" +
            "★ 断言钉的是「非 Call 阶段直接返回」（!= 提前 return）；若执行器改成 if (== Call) {…} 的" +
            "正向分支，这里要跟着改指向，别删断言 —— 行为侧另有 " +
            "LiveEvalExecutorTests.Execute_CollectsAnswerAndTools_IgnoringResultPhase 守着");

        // ── U61 桌面端回退入口（2026-12-02，RewindToMessage）──────────────────
        var rewindVm = CodeOnly(Read("src/ChatModule/ViewModels/ChatPanelViewModel.cs"));

        Check("U61a 桌面聊天有「从这里重新开始」（回退）入口，且走历史截断",
            xaml.Contains("RewindToMessageCommand")
            && xaml.Contains("从这里重新开始")
            && rewindVm.Contains("DelegateCommand<ChatItem> RewindToMessageCommand")
            && rewindVm.Contains("TruncateHistoryAfterAsync(new DateTimeOffset(item.Time))"),
            "只有控制台有 /rewind ⇒ 桌面用户想「改一下刚才那句」只能新开一轮，" +
            "模型仍按错的上下文答（重新发送是追加，不是回退）");

        Check("U61b 回退删不掉就什么都不做（界面与历史不能错位）",
            rewindVm.Contains("if (removed <= 0)")
            && rewindVm.Contains("还没有落进模型历史")
            && rewindVm.Contains("Messages.RemoveAt(i)"),
            "先清 UI 再删历史：删不掉时用户以为删了、模型还记着 —— 下一轮答得更莫名其妙");

        // ── U62 Agent 控制台暗色小按钮 + 输入行垂直居中（2026-12-03 用户实测）───
        // ① 默认 WPF Button 模板的 IsMouseOver / IsEnabled=False 是模板触发器刷浅底，
        //    本地 Background="Transparent" 压不住 ⇒ 复制回答在禁用态浅底+浅字看不清。
        //    修法必须是显式模板四态都给暗色，不能只改 Background 属性。
        // ② 输入行：文本框内容 Top + 附件/停止按钮 Bottom ⇒ 三者不在同一条中线。
        Check("U62 暗色小按钮＋输入行垂直居中",
            agentXaml.Contains("x:Key=\"AgentGhostButton\"")
            && agentXaml.Contains("Property=\"IsEnabled\" Value=\"False\"")
            && agentXaml.Contains("TargetName=\"Bd\" Property=\"Background\" Value=\"#1A2028\"")
            && agentXaml.Contains("Style=\"{StaticResource AgentGhostButton}\"")
            && agentXaml.Contains("Content=\"⧉ 复制回答\"")
            && agentXaml.Contains("Content=\"📎 附件\"")
            && agentXaml.Contains("VerticalContentAlignment=\"Center\"")
            && !agentXaml.Contains("VerticalAlignment=\"Bottom\""),
            "默认模板悬停/禁用会刷浅底吃掉浅色文字；输入行 Top+Bottom 不在同一中线上");

        // ── U65~U67 中英等宽字体契约（2026-12-03）─────────────────────────
        // Consolas 只有西文等宽，中文回退到比例字体 ⇒ 中英混排的 Markdown 表格/缩进会错位。
        // 改为把 Maple Mono CN（中文=2×英文宽）嵌进 Shared.dll，全仓 XAML 只经 MonoFont 资源引用。
        var sharedProj = Read("src/Shared/Shared.csproj");
        var darkTheme = Read("src/Shared/Resources/DarkTheme.xaml");
        var regularTtf = Path.Combine(root, "src", "Shared", "Resources", "Fonts", "MapleMono-CN-Regular.ttf");
        var boldTtf = Path.Combine(root, "src", "Shared", "Resources", "Fonts", "MapleMono-CN-Bold.ttf");

        Check("U65 等宽字体随产品嵌入 Shared.dll",
            File.Exists(regularTtf) && File.Exists(boldTtf)
            && new FileInfo(regularTtf).Length > 5 * 1024 * 1024
            && sharedProj.Contains("Resources\\Fonts\\MapleMono-CN-Regular.ttf")
            && sharedProj.Contains("Resources\\Fonts\\MapleMono-CN-Bold.ttf"),
            "字体不随包 ⇒ 目标机器回退 Consolas，中文不等宽；文件 >5MB 才算真含中日字形");

        Check("U66 MonoFont 指向嵌入字体且保留系统回退",
            darkTheme.Contains("Shared;component/Resources/Fonts/#Maple Mono CN")
            && darkTheme.Contains("Cascadia Code, Consolas, Courier New"),
            "pack URI 写错 ⇒ 字体加载失败；没有系统回退 ⇒ 加载失败时界面空白");

        var xamlHardConsolas = Directory.GetFiles(Path.Combine(root, "src"), "*.xaml", SearchOption.AllDirectories)
            .Where(p => !p.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar)
                     && !p.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar))
            .Select(p => (Path: p, Text: File.ReadAllText(p)))
            .Where(x => x.Text.Contains("FontFamily=\"Consolas")).ToList();
        Check("U67 全仓 XAML 无硬编码 Consolas（统一走 MonoFont）",
            xamlHardConsolas.Count == 0,
            xamlHardConsolas.Count == 0 ? null
                : "残留: " + string.Join(", ", xamlHardConsolas.Take(5).Select(x => Path.GetFileName(x.Path))));

        // ── U68 分隔条预览模式（2026-12-03）─────────────────────────────────
        // 拖拽改宽度时，MarkdownViewer 里所有可见长消息都要重新 Measure/Arrange（换行位置变了）。
        // 历史越长越卡 —— 不是条数问题，是「可见项在每一步鼠标移动时反复重排」。
        // ShowsPreview=True 让拖动只画预览线，松开鼠标才真正重排，是这类重内容的标准做法。
        var mainWindowXaml = Read("src/TestStudio/Views/MainWindow.xaml");
        var splitterTargets = new[]
        {
            ("TreeSplitter_DragCompleted", "Tree/资源树"),
            ("AiSplitter_DragCompleted", "AI/右侧聊天"),
            ("LogSplitter_DragCompleted", "Log/底部日志"),
        };
        var missingPreview = splitterTargets
            .Where(t =>
            {
                int at = mainWindowXaml.IndexOf(t.Item1, StringComparison.Ordinal);
                if (at < 0) return true;
                int start = mainWindowXaml.LastIndexOf("<GridSplitter", at, StringComparison.Ordinal);
                int end = mainWindowXaml.IndexOf("/>", at, StringComparison.Ordinal);
                return start < 0 || end < 0 || !mainWindowXaml[start..end].Contains("ShowsPreview=\"True\"");
            })
            .Select(t => t.Item2).ToList();
        Check("U68 MainWindow 三条分隔条均为预览模式（拖动不实时重排）",
            missingPreview.Count == 0,
            missingPreview.Count == 0 ? null : "缺 ShowsPreview: " + string.Join(", ", missingPreview));

        // 右侧会话历史分隔条：Visibility 里带 IsSessionOpen 的那条必须 ShowsPreview。
        // 用「从 IsSessionOpen 锚点向前找最近的 <GridSplitter 且距离 < 400 字符」定位，
        // 不能全局 LastIndexOf（文件中还有输入框那条 GridSplitter，会找错）。
        // ★ 用原始文本（不 CodeOnly）：CodeOnly 会处理注释，可能改变属性邻接关系。
        string chatXamlRaw = Read("src/ChatModule/Views/ChatPanel.xaml");
        bool rightPreview = System.Text.RegularExpressions.Regex.IsMatch(
            chatXamlRaw,
            "<GridSplitter[\\s\\S]{0,300}?ShowsPreview=\"True\"[\\s\\S]{0,300}?IsSessionOpen");
        Check("U68b ChatPanel 右侧会话历史分隔条为预览模式",
            rightPreview,
            "右侧历史+长消息拖拽时实时重排 ⇒ 卡顿；应只画预览线，松开再应用");

        // ── U69 右侧历史分区：折叠不占空间、展开占满（2026-12-03）───────────
        // ★ 必须和左侧资源管理器（ExplorerPanel）用**同一个 SectionSplitPanel**：
        //   折叠的 Expander 只占 25px 标题条，展开的平分剩余全部空间
        //   （(totalHeight - collapsedTotal) / expandedCount）。
        //   内层 ListBox 自带 ScrollViewer 在该确定高度内独立滚；外层不滚。
        // 演进史（都是坑）：① 大 ScrollViewer+ItemsControl 整列表一起滚；② 虚拟化 ListBox
        //   3 组无意义+吞滚轮；③ 禁内层滚动只能拖条；④ UniformGrid Rows=3 强制三等分
        //   ——折叠的也占 1/3、展开的也只占 1/3，不符"折叠不占、展开占满"。
        bool outerUsesItemsControl = chatXamlRaw.Contains("<ItemsControl ItemsSource=\"{Binding SessionGroups}\"");
        bool usesSectionSplit = chatXamlRaw.Contains("<controls:SectionSplitPanel />");
        bool noUniformGrid = !chatXamlRaw.Contains("<UniformGrid Rows=\"3\"");
        bool noOuterScroll = !System.Text.RegularExpressions.Regex.IsMatch(
            chatXamlRaw, "<ScrollViewer[^>]*>\\s*<ItemsControl ItemsSource=\"\\{Binding SessionGroups\\}\"");

        // ★ 必须从 SessionGroups 之后找 Sessions（文件里另有顶栏 RecentSessions 的 ListBox）。
        int groupsAt = chatXamlRaw.IndexOf("ItemsSource=\"{Binding SessionGroups}\"", StringComparison.Ordinal);
        int sessionsAt = groupsAt >= 0
            ? chatXamlRaw.IndexOf("ItemsSource=\"{Binding Sessions}\"", groupsAt, StringComparison.Ordinal)
            : -1;
        int innerEnd = sessionsAt > 0 ? chatXamlRaw.IndexOf("SelectionChanged=\"RightSessionListBox", sessionsAt, StringComparison.Ordinal) : -1;
        string innerStart = sessionsAt > 0 && innerEnd > sessionsAt
            ? chatXamlRaw[chatXamlRaw.LastIndexOf("<ListBox", sessionsAt, StringComparison.Ordinal)..innerEnd]
            : "";
        bool innerScrollsItself = innerStart.Contains("ScrollViewer.VerticalScrollBarVisibility=\"Auto\"");

        // 两分区：今天 / 更早以前（昨天并入更早以前），和资源树一样展开平分空间。
        string chatVmRaw = Read("src/ChatModule/ViewModels/ChatPanelViewModel.cs");
        bool twoGroups = chatVmRaw.Contains("\"今天\", \"更早以前\"") && !chatVmRaw.Contains("\"昨天\"");

        Check("U69 右侧历史：两分区 + 折叠不占空间、展开占满（SectionSplitPanel）",
            outerUsesItemsControl && usesSectionSplit && noUniformGrid && noOuterScroll && innerScrollsItself && twoGroups,
            "必须用 SectionSplitPanel（和资源管理器一致）；分组必须是今天/更早以前两组；"
            + "内层 ListBox 自带 ScrollViewer(Auto) 独立滚");

        Console.WriteLine();
        Console.WriteLine($"========== 汇总: {_pass} PASS / {_fail} FAIL ==========");
        Console.WriteLine($"{_pass}/{_fail} —— UI 性能契约");
        return _fail == 0 ? 0 : 1;
    }
}
