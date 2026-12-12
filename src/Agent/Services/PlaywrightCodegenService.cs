using Core.Interfaces;
using Core.Services;
using Core.Models;
using Microsoft.Playwright;
using Newtonsoft.Json;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace Agent.Services;

public class PlaywrightCodegenService : IPlaywrightCodegenService
{
    private readonly IPromptService _promptService;

    private IAgentService _agentService;

    private IAgentFactory _agentFactory;

    private readonly ILogService _logService;


    public PlaywrightCodegenService(IPromptService promptService, IAgentFactory agentFactory, ILogService logService)
    {
        _promptService = promptService;
        _agentFactory = agentFactory;
        _logService = logService;
    }

    // CLI codegen（外部进程）
    public async Task<CodegenResult> StartRecordingAsync(string url, string browser, CancellationToken ct)
    {
        var result = await StartCliCodegenAsync(url, browser, ct);
        // ★ 修复：旧写法 `if (result.Success) return result; return new CodegenResult{Success=false};`
        //   会把 Error 原因丢掉，UI 只看到"失败"看不到为什么。直接透传。
        return result;
    }

    private static string? FindPlaywrightScript()
    {
        var baseDir = AppDomain.CurrentDomain.BaseDirectory;
        var patterns = new[]
        {
            Path.Combine(baseDir, "playwright.ps1"),
            Path.Combine(baseDir, ".playwright", "playwright.ps1"),
            Directory.GetFiles(baseDir, "playwright.ps1",
                SearchOption.AllDirectories).FirstOrDefault() ?? ""
        };
        return patterns.FirstOrDefault(File.Exists);
    }

    /// <summary>查找 Playwright Node CLI 入口（bin 目录下的 .playwright 包）</summary>
    private static string? FindNodeCli()
    {
        var baseDir = AppDomain.CurrentDomain.BaseDirectory;
        try
        {
            return Directory.GetFiles(baseDir, "cli.js", SearchOption.AllDirectories)
                .FirstOrDefault(p => p.Contains(".playwright") && p.Contains("package"));
        }
        catch { return null; }
    }

    /// <summary>查找 Playwright 自带的 node 可执行文件</summary>
    private static string? FindBundledNode()
    {
        var baseDir = AppDomain.CurrentDomain.BaseDirectory;
        try
        {
            var candidates = Directory.GetFiles(baseDir, "node.exe", SearchOption.AllDirectories)
                .Where(p => p.Contains(".playwright"))
                .ToList();
            return candidates.FirstOrDefault(p => p.Contains("win32"))
                   ?? candidates.FirstOrDefault();
        }
        catch { return null; }
    }

    // ── CLI 方式：调用 playwright codegen ──
    // ★ 修复：旧实现只认 pwsh + playwright.ps1，找不到脚本直接失败。
    //   现增加 fallback 链：pwsh+ps1 → 内置 node CLI → npx。
    private async Task<CodegenResult> StartCliCodegenAsync(string url, string browser, CancellationToken ct)
    {
        var outputFile = Path.Combine(Path.GetTempPath(), $"pw_codegen_{DateTime.Now:yyyyMMddHHmmss}.cs");

        // 修改启动逻辑
        var args = $"codegen --ignore-https-errors --output \"{outputFile}\"";//默认

        if (browser == "chrome" || browser == "msedge")
        {
            // 如果选了具体渠道，需要特殊处理参数
            args = $"codegen --channel {browser} --ignore-https-errors --output \"{outputFile}\"";
        }

        if (!string.IsNullOrEmpty(url)) args += $" \"{url}\"";

        var pwScript = FindPlaywrightScript();
        ProcessStartInfo psi;

        if (!string.IsNullOrEmpty(pwScript))
        {
            psi = new ProcessStartInfo
            {
                FileName = "pwsh",
                Arguments = $"-File \"{pwScript}\" {args}",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = false
            };
        }
        else
        {
            var nodeCli = FindNodeCli();
            if (nodeCli != null)
            {
                var nodeExe = FindBundledNode() ?? "node";
                psi = new ProcessStartInfo
                {
                    FileName = nodeExe,
                    Arguments = $"\"{nodeCli}\" {args}",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = false
                };
                _logService.AddLog("PlaywrightCodegenService",
                    $"使用 Node CLI 录制: {nodeExe} {nodeCli}", "info");
            }
            else
            {
                psi = new ProcessStartInfo
                {
                    FileName = "npx",
                    Arguments = $"-y playwright@latest {args}",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = false
                };
                _logService.AddLog("PlaywrightCodegenService",
                    "未找到本地 Playwright，回退 npx 在线安装（首次较慢）", "warning");
            }
        }

        var process = new Process { StartInfo = psi };

        // 捕获 stderr，录制启动失败时可诊断（旧代码整段被注释掉）
        var stderrLines = new System.Collections.Concurrent.ConcurrentQueue<string>();
        process.ErrorDataReceived += (s, e) =>
        {
            if (!string.IsNullOrEmpty(e.Data)) stderrLines.Enqueue(e.Data);
        };

        try
        {
            process.Start();
            process.BeginErrorReadLine();
        }
        catch (Exception ex)
        {
            return new CodegenResult
            {
                Success = false,
                Error = $"录制进程启动失败: {ex.Message}（请确认已安装 PowerShell 7 或 Node.js）"
            };
        }

        // 等待用户完成录制
        await process.WaitForExitAsync(ct);

        if (!File.Exists(outputFile))
        {
            string stderr = string.Join(" | ", stderrLines);
            return new CodegenResult
            {
                Success = false,
                Error = string.IsNullOrEmpty(stderr)
                    ? "录制已取消或未生成代码"
                    : $"录制未生成代码，进程输出: {TruncateForError(stderr)}"
            };
        }

        var code = await File.ReadAllTextAsync(outputFile, ct);
        File.Delete(outputFile);

        // ★ 2026-10-30：**保留原始录制脚本**再解析。
        //   旧实现「读完即删」⇒ 用户报「输入了账号和密码，产物只有一步 type，
        //   而且填的值还是账号」时，盘上没有任何原始证据，只能靠猜。
        //   录制产物是唯一真源，必须留痕（这也是复查"步骤被吞"的唯一手段）。
        ArchiveRawCode(code);

        var parsed = ParseGeneratedCode(code);
        LogParseReconciliation(code, parsed);

        return new CodegenResult
        {
            Success = true,
            RawCode = code,
            ParsedSteps = parsed,
        };
    }

    /// <summary>原始 codegen 脚本留档（最近 30 份，超出滚动删除）。</summary>
    private void ArchiveRawCode(string code)
    {
        try
        {
            string dir = Path.Combine(Core.Services.DataRoot.Resolve(), "Recordings");
            Directory.CreateDirectory(dir);
            string file = Path.Combine(dir, $"codegen_{DateTime.Now:yyyyMMdd_HHmmss}.cs");
            File.WriteAllText(file, code);
            foreach (var old in new DirectoryInfo(dir).GetFiles("codegen_*.cs")
                         .OrderByDescending(f => f.LastWriteTime).Skip(30))
            {
                try { old.Delete(); } catch { /* 滚动清理失败忽略 */ }
            }
            _logService.AddLog("PlaywrightCodegenService",
                $"原始录制脚本已留档（问题复盘用）: {file}", "info");
        }
        catch (Exception ex)
        {
            _logService.AddLog("PlaywrightCodegenService",
                $"留档录制脚本失败（忽略，不影响录制）: {ex.Message}", "warning");
        }
    }

    /// <summary>
    /// 解析对账：脚本里的**真实动作数** vs 解析出的步骤数。
    ///
    /// 为什么必须有这一步：步骤被静默吞掉时，用例只是"少做了一件事"，
    /// 跑出来的结论仍然看起来正常（假绿），用户根本不会察觉。
    /// 实测案例：登录页输账号 + 输密码两步，产物只剩一步且值还是账号。
    /// 对账不打平就写 warning，让问题在录制当场暴露，而不是等执行出错。
    /// </summary>
    private void LogParseReconciliation(string code, List<ToolCallStep> steps)
    {
        try
        {
            var actionRe = new Regex(
                @"\.(ClickAsync|FillAsync|PressAsync|CheckAsync|UncheckAsync|" +
                @"SelectOptionAsync|GotoAsync|SetInputFilesAsync|DoubleClickAsync)\s*\(",
                RegexOptions.Compiled);
            int actions = actionRe.Matches(code).Count;

            // 刨掉解析器自动补的上下文步骤，只数真实动作
            int real = steps.Count(s => s.ToolName is not
                ("switch_to_iframe" or "switch_to_main_frame" or "wait_for_load_state"));

            // ★ 2026-10-31：**逐行认领**，不再只比数量。
            //
            // 只比数量会互相抵消：实测有一条用例
            //   输入框「Click + Press + Fill」三行合并成一步（-2），
            //   同时 GetByRole(Button)+Filter("^$")（图标按钮）整行被吞（-1），
            //   数量恰好打平 → 对账显示"一致"，可实际少了「点 + 号」这件事，
            //   跑起来表现为后面"找不到弹窗里的元素"，用户完全看不出是录制丢步。
            //
            // 逐行认领的判据：脚本里每个动作行，都必须被某条步骤的 RawLine 认领。
            var actionLines = code.Split('\n')
                                  .Select(l => l.Trim())
                                  .Where(l => l.Length > 0 && actionRe.IsMatch(l))
                                  .ToList();
            var claimed = new HashSet<string>(
                steps.Where(s => !string.IsNullOrWhiteSpace(s.RawLine)).Select(s => s.RawLine.Trim()),
                StringComparer.Ordinal);
            var unclaimed = actionLines.Where(l => !claimed.Contains(l)).ToList();

            if (unclaimed.Count > 0)
            {
                _logService.AddLog("PlaywrightCodegenService",
                    $"录制解析对账：有 {unclaimed.Count} 个动作行没被解析成步骤"
                    + "（这些动作回放时不会执行 = 用例少做事，可能假绿）：\n"
                    + string.Join("\n", unclaimed.Select(l => "  · " + TruncateForError(l))),
                    "warning");
            }

            bool ok = actions == real && unclaimed.Count == 0;
            _logService.AddLog("PlaywrightCodegenService",
                ok
                    ? $"录制解析对账：脚本动作 {actions} 个 → 步骤 {real} 个（一致）"
                    : $"录制解析对账：脚本动作 {actions} 个 → 步骤 {real} 个（差 {actions - real} 个，"
                      + $"未被认领 {unclaimed.Count} 行；"
                      + "原始脚本已留档，可在 TestStudio/Recordings 复查）",
                ok ? "info" : "warning");
        }
        catch { /* 对账失败不影响录制主流程 */ }
    }

    private static string TruncateForError(string s) =>
        s.Length <= 300 ? s : s[..300] + "...";

    public async Task<string> GetCurrentPageHtmlAsync()
    {
        try
        {
            using var playwright = await Playwright.CreateAsync();
            // 尝试连接，设置一个很短的超时
            var browser = await playwright.Chromium.ConnectOverCDPAsync("http://127.0.0.1:9222", new()
            {
                Timeout = 1000 // 1秒连不上就走 catch
            });

            var page = browser.Contexts.SelectMany(c => c.Pages)
                      .FirstOrDefault(p => !p.Url.StartsWith("extension://") && !p.Url.Contains("background"));

            if (page == null) return "";
            return await page.ContentAsync();
        }
        catch (Exception)
        {
            // 录制开始的前几秒，浏览器还没起来，这里必然会报 ECONNREFUSED
            // 我们直接返回空字符串，等待下一次循环轮询
            return "";
        }
    }


    // 在 GetCurrentPageHtmlAsync 抓取到内容后处理
    private string CleanHtml(string html)
    {
        if (string.IsNullOrEmpty(html)) return "";
        // 移除样式、脚本和注释，减小体积
        var res = Regex.Replace(html, "<script[\\s\\S]*?</script>", "", RegexOptions.IgnoreCase);
        res = Regex.Replace(res, "<style[\\s\\S]*?</style>", "", RegexOptions.IgnoreCase);
        res = Regex.Replace(res, "<!--[\\s\\S]*?-->", "", RegexOptions.IgnoreCase);
        return res;
    }


    #region TestCase

    // 解析 Playwright C# 代码 → ToolCallStep 列表
    // ★ 修复：旧实现丢失 iframe 上下文——`page.FrameLocator("iframe").GetByText("新建").ClickAsync()`
    //   这类内联写法只产出 click_by_text，回放时在主页面点不到 iframe 里的按钮。
    //   现按行维护 frame 状态机，上下文变化时自动补 switch_to_iframe / switch_to_main_frame。
    public List<ToolCallStep> ParseGeneratedCode(string csharpCode)
    {
        var steps = new List<ToolCallStep>();
        if (string.IsNullOrWhiteSpace(csharpCode)) return steps;

        // emittedFrame = 已产出步骤当前所在的 frame 选择器（null = 主页面）
        string? emittedFrame = null;

        // ★ 2026-10-29：**只有录制里真的出现过帧语义**（FrameLocator / MainFrame）才写 Frame。
        //   否则一律留 null、退回执行期兜底 —— 因为"iframe 内的操作被录成 page.xxx"时，
        //   我们无法从字符串分清"这个页面没有 iframe"和"录制器没记 frame"，
        //   强行全标 main 会把原本靠猜能对的情况变成必错。宁可不写，不写错。
        bool sawFrameEvidence = false;

        foreach (var rawLine in csharpCode.Split('\n'))
        {
            var line = rawLine.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith("//")) continue;
            if (line.StartsWith("using ") || line.StartsWith("var playwright") ||
                line.StartsWith("var browser") || line.StartsWith("var context") ||
                line.StartsWith("var page =") || line.Contains("LaunchAsync") ||
                line.Contains("NewContextAsync") || line.Contains("NewPageAsync"))
                continue;

            // ── frame 上下文追踪 ──
            // 1) 显式 MainFrame → 回主页面
            // 2) 行内 FrameLocator("x") → 进入该 frame（取最后一个，兼容嵌套链）
            // 3) page. 直接调用（非 FrameLocator）→ 主页面操作
            // 4) 其余（frameLocator.xxx 变量续行）→ 继承当前 frame
            bool lineHasMainFrame = line.Contains("MainFrame");
            var frameMatches = Regex.Matches(line, @"FrameLocator\(([""'])(?<f>.*?)\1\)");
            string? lineFrame = frameMatches.Count > 0
                ? frameMatches[^1].Groups["f"].Value
                : null;
            bool lineIsPageDirect = Regex.IsMatch(line, @"\bpage\.(?!FrameLocator)");

            if (lineHasMainFrame || frameMatches.Count > 0) sawFrameEvidence = true;

            var step = TryParsePlaywrightLine(line);
            if (step == null) continue;

            // 帧切换步骤自身 → 直接落库并同步状态（选择器归一化：动态编号回放必失效）
            if (step.ToolName == "switch_to_iframe")
            {
                emittedFrame = step.Args.TryGetValue("selector", out var fs) && !string.IsNullOrEmpty(fs)
                    ? NormalizeFrameSelector(fs) ?? "iframe"
                    : "iframe";
                step.Frame = emittedFrame;              // ★ 步骤自带帧归属
                steps.Add(step);
                continue;
            }
            if (step.ToolName == "switch_to_main_frame")
            {
                emittedFrame = null;
                step.Frame = TestCaseStep.FrameMain;                 // ★ 步骤自带帧归属
                steps.Add(step);
                continue;
            }

            // ── 操作步骤：按行级 frame 推断目标上下文，变化时补 switch ──
            //   ★ 行内 FrameLocator 的选择器先归一化再比较/落库，
            //     否则录制到的 #sframe611 与稳定态 iframe 每次比较都"不同"→ 每行都补 switch。
            string? targetFrame = lineHasMainFrame
                ? null
                : (lineFrame != null
                    ? NormalizeFrameSelector(lineFrame)
                    : (lineIsPageDirect ? null : emittedFrame));

            // ★ 2026-10-29：无论补不补 switch，**每个操作步骤都写死绝对归属**。
            //   旧实现只靠插入的 switch_to_iframe 表达上下文；一旦 AI 重写步骤把 switch 删了/
            //   挪了，或录制时根本没产出 FrameLocator 证据，就整个丢失（用户实测：
            //   「进 iframe 后点历史查询 → 未找到」的产品级病灶）。
            step.Frame = targetFrame ?? TestCaseStep.FrameMain;

            if (targetFrame != emittedFrame)
            {
                if (targetFrame == null)
                {
                    steps.Add(new ToolCallStep
                    {
                        ToolName = "switch_to_main_frame",
                        Args = new(),
                        Comment = "切回主页面（帧上下文变化，自动补全）",
                        RawLine = line,
                        Frame = TestCaseStep.FrameMain
                    });
                }
                else
                {
                    steps.Add(new ToolCallStep
                    {
                        ToolName = "switch_to_iframe",
                        Args = new() { ["selector"] = targetFrame },
                        Comment = $"进入 iframe [{targetFrame}]（帧上下文变化，自动补全）",
                        RawLine = line,
                        Frame = targetFrame
                    });
                }
                emittedFrame = targetFrame;
            }

            steps.Add(step);

            // navigate 后自动补网络空闲等待，避免回放时序竞争
            if (step.ToolName == "navigate")
            {
                steps.Add(new ToolCallStep
                {
                    ToolName = "wait_for_load_state",
                    Args = new() { ["state"] = "networkidle" },
                    Comment = "等待页面加载完成（导航后自动补全）",
                    RawLine = line,
                    Frame = targetFrame ?? TestCaseStep.FrameMain
                });
            }
        }

        // ★ 没有帧证据 → 一律不写归属（旧用例行为），交执行期启发式 + 工具级兜底
        if (!sawFrameEvidence)
        {
            foreach (var s in steps) s.Frame = null;
        }

        return steps;
    }

    /// <summary>
    /// 录制帧选择器归一化（★ 回放侧 PlaywrightTools.StripDynamicFrameNo 委托本方法，单一真源）：
    /// SUT 每次菜单导航都重建 iframe，id/name 带运行期编号（#sframe611 / iframe[name='radpFrame611']），
    /// 原样落盘回放必失效（"录制步骤根本走不通"的直接原因之一）。
    ///   #sframe611 / iframe#sframe611 → iframe
    ///   iframe[name='radpFrame611']  → iframe[name^='radpFrame']
    /// 稳定形态（url= / name= / name^= / nth / 无编号）原样返回；空 → null。
    /// </summary>
    public static string? NormalizeFrameSelector(string? sel)
    {
        if (string.IsNullOrWhiteSpace(sel)) return null;
        var s = sel.Trim();

        // ★ 2026-10-30：先还原 C# 字符串**转义**。
        //   codegen 生成的源码是 `page.FrameLocator("iframe[name=\"radpFrame611\"]")`，
        //   正则捕获到的值带着反斜杠（`iframe[name=\"radpFrame611\"]`）。
        //   带着 `\` 去匹配下面的 `['"]` 全部失配 ⇒ 归一化静默失效 ⇒
        //   把「运行期动态编号」原样落进步骤 —— 回放时编号早变了，切帧必然找不到。
        s = s.Replace("\\\"", "\"").Replace("\\'", "'");

        if (s.StartsWith("url=") || s.StartsWith("name=")) return s;
        // iframe#abc123 / #abc123（id 以 3 位以上数字结尾 = 运行期编号）
        if (Regex.IsMatch(s, @"^(iframe)?#[A-Za-z_][\w-]*\d{3,}$")) return "iframe";
        // iframe[name='radpFrame611'] → iframe[name^='radpFrame']
        var m = Regex.Match(s, @"^iframe\[name=(?<q>['\x22])(?<name>.+?)\k<q>\]$");
        if (m.Success)
        {
            var name = m.Groups["name"].Value;
            var stripped = Regex.Replace(name, @"\d{3,}$", "");
            if (stripped.Length > 0 && stripped != name)
                return $"iframe[name^='{stripped}']";
        }
        return s;
    }

    /// <summary>
    /// 计算每个原始步骤执行时所在的帧选择器（null = 主页面）。
    /// 输入是 <see cref="ParseGeneratedCode"/> 的产物（已含自动补的 switch 步骤）。
    /// </summary>
    public static List<string?> ComputeFrameContexts(List<ToolCallStep> steps)
    {
        var ctx = new List<string?>();
        string? cur = null;
        foreach (var s in steps)
        {
            if (s.ToolName == "switch_to_iframe")
                cur = s.Args.TryGetValue("selector", out var sel) && !string.IsNullOrEmpty(sel)
                    ? sel : "iframe";
            else if (s.ToolName == "switch_to_main_frame")
                cur = null;
            ctx.Add(cur);
        }
        return ctx;
    }

    /// <summary>
    /// 用原始录制步骤的帧上下文校正 AI 生成的步骤——
    /// 替代旧实现"对每个内容操作盲目插入 switch_to_iframe index=0"（用户报的
    /// 「后处理一直加 iframe 逻辑」+「AI 不停切换 iframe」的病灶）：
    ///  - 仅在有录制证据且状态不符时插 switch，选择器用归一化后的稳定形态；
    ///  - AI 自己插的 switch 去重（同帧重复切 / 主页面重复切回 → 删除）；
    ///  - 菜单步骤强制主页面；
    ///  - 无证据不插——回放侧有跨帧兜底 + 失败上下文提示，AI 可一步收敛，
    ///    远比插一个可能指错帧的 index=0 安全。
    /// </summary>
    public static List<ToolCallStep> MergeFrameContext(
        List<ToolCallStep> aiSteps, List<ToolCallStep> originalParsed, List<string> menuTexts)
    {
        var origCtx = ComputeFrameContexts(originalParsed);
        var result = new List<ToolCallStep>();
        string? state = null;   // 当前帧选择器（null = 主页面；"iframe" = 泛化未知具体帧）
        int p = 0;              // 原始步骤游标（顺序对齐）

        static bool SameFrame(string? a, string? b)
        {
            if (a == null || b == null) return a == b;
            if (a == "iframe" || b == "iframe") return true;   // 泛化 iframe 视为同层
            return a == b || NormalizeFrameSelector(a) == NormalizeFrameSelector(b);
        }

        foreach (var ai in aiSteps)
        {
            // ── AI 自己的切换步骤：去重后保留 ──
            if (ai.ToolName == "switch_to_iframe")
            {
                bool hasSel = ai.Args.TryGetValue("selector", out var s) && !string.IsNullOrEmpty(s);
                if (!hasSel)
                {
                    // index 形态：原样保留；已在某帧则视为重复切换删除
                    if (state != null) continue;
                    ai.Frame = "iframe";
                    result.Add(ai);
                    state = "iframe";
                    continue;
                }
                var target = NormalizeFrameSelector(s) ?? s;
                if (SameFrame(state, target)) continue;
                ai.Args["selector"] = target;
                ai.Frame = target;                       // ★ 步骤自带帧归属
                result.Add(ai);
                state = target;
                continue;
            }
            if (ai.ToolName == "switch_to_main_frame")
            {
                if (state == null) continue;   // 已在主页面 → 删
                ai.Frame = TestCaseStep.FrameMain;
                result.Add(ai);
                state = null;
                continue;
            }

            // ── 录制证据：顺序对齐（工具名相同即认为对应） ──
            string? evidence = null;
            bool found = false;
            int scan = p;
            while (scan < originalParsed.Count)
            {
                if (originalParsed[scan].ToolName == ai.ToolName)
                {
                    evidence = origCtx[scan];
                    p = scan + 1;
                    found = true;
                    break;
                }
                scan++;
            }

            // ── 菜单步骤永远在主页面 ──
            bool isMenu = ai.ToolName == "click_by_text"
                && ai.Args.TryGetValue("text", out var mt) && menuTexts.Contains(mt);

            string? want = isMenu ? null : evidence;
            if (found && !SameFrame(state, want))
            {
                if (want == null)
                    result.Add(new ToolCallStep
                    {
                        ToolName = "switch_to_main_frame",
                        Args = new(),
                        Comment = "切回主页面（帧上下文校正）",
                        Frame = TestCaseStep.FrameMain
                    });
                else
                    result.Add(new ToolCallStep
                    {
                        ToolName = "switch_to_iframe",
                        Args = new() { ["selector"] = want },
                        Comment = $"进入 iframe [{want}]（帧上下文校正）",
                        Frame = want
                    });
                state = want;
            }

            // ★ 2026-10-29：AI 重写后的每一步也写死绝对归属。
            //   以前只有录制的原始步骤带上下文，AI 步骤全靠执行期全局状态 + 启发式
            //   （TestRunViewModel.SyncContextAsync 按"步骤文案里有没有菜单名"猜）——
            //   菜单在 iframe 外、功能在 iframe 内时必错。
            ai.Frame = state ?? TestCaseStep.FrameMain;
            result.Add(ai);
        }
        return result;
    }

    // 取 head 子串中最后一个匹配指定正则的捕获组值（从右向左定位，链式调用取最内层）
    private static string? LastMatch(string head, string pattern)
    {
        var m = Regex.Matches(head, pattern);
        if (m.Count == 0) return null;
        var last = m[^1];
        foreach (var g in last.Groups.Cast<System.Text.RegularExpressions.Group>().Reverse())
        {
            // 取最后一个非空的捕获组
            if (g.Success && !string.IsNullOrEmpty(g.Value))
                return g.Value;
        }
        return null;
    }

    /// <summary>
    /// 判断一段「可访问名」是否其实是输入框的 placeholder 提示语。
    ///
    /// 为什么需要：codegen 对无 &lt;label&gt; 的输入框会生成
    /// <c>GetByRole(AriaRole.Textbox, new() { Name = "请输入标签点" })</c> —— 这里的 Name
    /// 来自 placeholder（Element UI 的 el-input 没有 label）。若照旧写成 <c>label:xxx</c>，
    /// 执行侧 GetByLabel 必然找不到（用户 2026-10-29 实测报「输入框未找到」）。
    /// 这是**选择定位策略**而非猜执行指令，判据是提示语形态，命中就产出 placeholder:。
    /// </summary>
    private static bool LooksLikePlaceholder(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var s = name.Trim();
        return s.Contains("请输入") || s.Contains("请选择") || s.StartsWith("请")
               || s.Contains("搜索") || s.Contains("关键字") || s.Contains("筛选")
               || s.Contains("输入");
    }

    /// <summary>
    /// 把 Playwright 的 .Filter(new() { HasText = "X" }) 合并进 CSS 选择器。
    /// Element UI 菜单的真实 codegen 形态是
    ///   Locator("li.el-menu-item").Filter(new() { HasText = "数据查询" }).ClickAsync()
    /// 旧实现丢弃过滤器 → 回放点击第一个菜单项（"系统概览"），完全点错目标
    /// （2026-10-15 真实浏览器 e2e 实测发现）。
    /// ★ 2026-10-31 增补 <c>HasTextRegex = new Regex("^X$")</c> 形态：
    ///   实测「locator("div").Filter(new() { HasTextRegex = new Regex("^DA$") }).Nth(2)」
    ///   旧实现只认 HasText，这条的文本约束被整体丢掉 → 变成裸 div（116 个匹配），
    ///   回放点第 1 个 → 点错。精确文本用 Playwright 原生的 <c>:text-is()</c>，
    ///   空文本（<c>^$</c>，图标按钮）无法用文本表达，保持原选择器不动。
    /// </summary>
    private static string MergeFilterIntoSelector(string selector, string head)
    {
        var result = selector;
        foreach (Match fm in Regex.Matches(head,
            @"\.Filter\(\s*new\(\)\s*\{\s*HasText\s*=\s*[""'](?<t>[^""']+)[""']\s*\}\s*\)"))
        {
            result += $":has-text(\"{fm.Groups["t"].Value}\")";
        }

        foreach (Match fm in Regex.Matches(head,
            @"\.Filter\(\s*new\(\)\s*\{\s*HasTextRegex\s*=\s*new Regex\(([""'])\^(?<t>.*?)\$\1\)\s*\}\s*\)"))
        {
            var t = fm.Groups["t"].Value;
            if (t.Length > 0 && !Regex.IsMatch(t, @"[\\^$.*+?()\[\]{}|]"))
                result += $":text-is(\"{t}\")";
        }

        return result;
    }

    /// <summary>
    /// AriaRole → 等价 CSS。用于 codegen 只记录了 role、没有可访问名的元素
    /// （最典型是图标按钮：文本为空，看上去"没有定位信息"，实际 role 还在）。
    /// </summary>
    private static string RoleToCss(string role) => role.ToLowerInvariant() switch
    {
        "button" => "button",
        "link" => "a",
        "cell" or "gridcell" => "td",
        "row" => "tr",
        "checkbox" => "input[type=\"checkbox\"]",
        "radio" => "input[type=\"radio\"]",
        "textbox" or "searchbox" => "input",
        "combobox" => "select",
        "img" => "img",
        "listitem" => "li",
        "menuitem" => "[role=\"menuitem\"]",
        "tab" => "[role=\"tab\"]",
        var r => $"[role=\"{r}\"]",
    };

    /// <summary>
    /// 提取 .Nth(n) 索引：贴在最终定位源上的 → index（元素序号）；
    /// 贴在前置行容器定位源（__row/tr/el-table）上的 → row（行号）。
    /// ★ e2e 实测：弹窗表格行内输入框无任何可区分属性，只能靠 (row, index) 定位——
    ///   Locator(".el-dialog .el-table__row").Nth(1).Locator("input").Nth(2).FillAsync("x")
    ///   → row=1, selector=input, index=2
    /// </summary>
    private static (int? row, int? index) ExtractNthIndices(string head)
    {
        var locRx = new Regex(
            @"(?:Locator\(([""'])(?<sel>[^""']+)\1\)" +
            @"|GetByPlaceholder\(([""'])(?<ph>[^""']+)\3\)" +
            @"|GetByLabel\(([""'])(?<lb>[^""']+)\4\)" +
            @"|GetByText\(([""'])(?<tx>[^""']+)\5\)" +
            @"|GetByRole\((?:[^()]|\([^()]*\))*\))");
        var matches = locRx.Matches(head).ToList();
        if (matches.Count == 0) return (null, null);

        int? row = null, index = null;
        for (int i = 0; i < matches.Count; i++)
        {
            var m = matches[i];
            var after = head[(m.Index + m.Length)..];
            // ★ 2026-10-31：`.Nth(k)` 常挂在 `.Filter(...)` 后面，不是紧贴定位源：
            //   Locator("div").Filter(new() { HasTextRegex = new Regex("^DA$") }).Nth(2).ClickAsync()
            //   旧正则要求 `^\s*\.Nth\(` 紧跟定位源，于是这条的 nth 被整体丢掉 →
            //   回放变成"116 处里点第 1 处"（用户实测日志原文就是这个）。
            //   现在跳过中间任意无参/含参链式调用再找 .Nth。
            var nthM = Regex.Match(after,
                @"^\s*(?:\.[A-Za-z]\w*\((?:[^()]|\([^()]*\))*\))*\s*\.Nth\((?<n>\d+)\)");
            if (!nthM.Success) continue;
            int n = int.Parse(nthM.Groups["n"].Value);
            string sel = m.Groups["sel"].Success ? m.Groups["sel"].Value : "(getby)";
            if (i == matches.Count - 1)
                index = n;                                   // 最终目标 → 元素序号
            else if (Regex.IsMatch(sel, @"__row|el-table|(^|[\s.,>])tr([\s.,>]|$)"))
                row = n;                                     // 前置行容器 → 行号
        }
        return (row, index);
    }

    private ToolCallStep? TryParsePlaywrightLine(string line)
    {
        // ── 0. 预检查：是否包含导出/下载关键字（用于后续语义转换） ──
        bool isExportKeyword = Regex.IsMatch(line, @"(导出|下载|Export|Download)", RegexOptions.IgnoreCase);

        // ── 1. 识别 Iframe 定位（FrameLocator） ──
        // 录制代码两种形态：
        //   a) 定义行：var frameLocator = page.FrameLocator("iframe");
        //   b) 内联行：await page.FrameLocator("iframe").GetByText("新建").ClickAsync();
        // a) 在此处直接产出 switch_to_iframe；b) 由 ParseGeneratedCode 的帧状态机补 switch。
        var frameMatch = Regex.Match(line, @"FrameLocator\(([""'])(?<frameSel>.*?)\1\)");
        string? frameSelector = frameMatch.Success ? frameMatch.Groups["frameSel"].Value : null;

        // ── 2. Expect 断言解析 ──
        // ★ 闭合括号不要求相邻：Playwright 实录里断言目标常带链式后缀
        //   （.First / .Nth(1) / .Filter(...)），旧正则硬编码 `\)\)\.To`
        //   只匹配「选择器括号紧跟 Expect 括号」一种形态 →
        //   `Expect(page.Locator(".el-table__row").First).ToBeVisibleAsync()`
        //   整行匹配失败被静默丢弃 → 断言丢失 = 假绿（T22.7 守护）。
        var m = Regex.Match(line,
            @"Expect\(.*?\.(?:GetByText|GetByRole|Locator)\(.*?[""'](?<sel>[^""']+)[""'].*?\)\.To(?<assert>\w+)Async\((?:[""'](?<expected>[^""']*)[""'])?\)");
        if (m.Success)
        {
            // 断言类型归一化：ToBeVisible/ToBeHidden→visible；ToHaveValue→value；
            // ToHaveText/ToContainText→contains（包含匹配更稳）
            string rawAssert = m.Groups["assert"].Value;
            string assertType = rawAssert switch
            {
                "BeVisible" or "BeHidden" => "visible",
                "HaveValue" => "value",
                _ => "contains"
            };
            string expected = assertType == "visible"
                ? (rawAssert == "BeHidden" ? "false" : "true")
                : m.Groups["expected"].Value;

            var (rowIdx, elIdx) = ExtractNthIndices(line);

            // ★ 链式 Locator(...).Nth(n) 的**最终目标**才是断言对象：
            //   Locator(".el-dialog .el-table__row").Nth(1).Locator("input").Nth(2)
            //   → 断言 selector 应取 "input"（与 Fill 分支一致）。
            //   旧实现取正则捕获的第一个 Locator（行容器），回放时作用域会拼出
            //   ".el-dialog .el-table__row >> nth=1 >> .el-dialog .el-table__row >> nth=2"
            //   → 行内没有嵌套行容器，永远不命中 → 假红断言。
            //   仅当存在最终 Nth 且末位定位源是 Locator 时覆盖，其余形态零变化。
            string assertSel = MergeFilterIntoSelector(m.Groups["sel"].Value, line);
            if (elIdx != null)
            {
                var lastLoc = LastMatch(line, @"Locator\(([""'])(?<v>[^""']+)\1\)");
                if (lastLoc != null) assertSel = MergeFilterIntoSelector(lastLoc, line);
            }

            var assertArgs = new Dictionary<string, string>
            {
                ["selector"] = assertSel,
                ["type"] = assertType,
                ["expected"] = expected
            };
            if (rowIdx != null) assertArgs["row"] = rowIdx.Value.ToString();
            if (elIdx != null) assertArgs["index"] = elIdx.Value.ToString();

            return new ToolCallStep
            {
                ToolName = "assert",
                IsAssertion = true,
                Args = assertArgs,
                Comment = $"断言 {assertSel} {rawAssert} \"{expected}\"" +
                          (rowIdx != null ? $"（第{rowIdx.Value + 1}行）" : "") +
                          (elIdx != null ? $"（第{elIdx.Value + 1}个）" : ""),
                RawLine = line
            };
        }

        // ── 3. 输入操作解析（Fill/Type）──
        // 从右向左取定位源：placeholder: / label: 优先，Locator 原样
        int fillIdx = line.IndexOf(".FillAsync", StringComparison.Ordinal);
        int typeIdx = line.IndexOf(".TypeAsync", StringComparison.Ordinal);
        int actionIdx = fillIdx >= 0 ? fillIdx : typeIdx;
        if (actionIdx > 0)
        {
            string head = line[..actionIdx];
            var valM = Regex.Match(line[actionIdx..], @"\.(?:FillAsync|TypeAsync)\(\s*[""'](?<val>[^""']*)[""']");
            if (valM.Success)
            {
                string? sel = null;
                var ph = LastMatch(head, @"GetByPlaceholder\(([""'])(?<v>[^""']+)\1\)");
                var lb = LastMatch(head, @"GetByLabel\(([""'])(?<v>[^""']+)\1\)");
                var roleName = LastMatch(head, @"Name\s*=\s*[""'](?<v>[^""']+)[""']");
                var loc = LastMatch(head, @"Locator\(([""'])(?<v>[^""']+)\1\)");

                if (ph != null) sel = $"placeholder:{ph}";
                else if (lb != null) sel = $"label:{lb}";
                else if (roleName != null)
                {
                    // ★ 2026-10-29：`GetByRole(Textbox, Name="...")` 里的 Name 是**可访问名**，
                    //   无 <label> 的输入框（Element UI 的 el-input 就是）可访问名取自
                    //   placeholder ⇒ 这里一律写 `label:请输入标签点`，执行侧 GetByLabel 恒 miss，
                    //   用户实测报「[TypeByLabelJs] [输入框未找到]: 请输入标签点」。
                    //   「请输入/搜索/关键字」这类提示语基本都是 placeholder，直接产出 placeholder:，
                    //   不靠执行期猜。真 label 形态仍走 label:（执行侧还有 placeholder 二级兜底）。
                    sel = LooksLikePlaceholder(roleName)
                        ? $"placeholder:{roleName}"
                        : $"label:{roleName}";
                }
                else if (loc != null) sel = MergeFilterIntoSelector(loc, head);

                var (rowIdx, elIdx) = ExtractNthIndices(head);

                var typeArgs = new Dictionary<string, string>
                {
                    ["selector"] = sel ?? ".el-input__inner",
                    ["text"] = valM.Groups["val"].Value
                };
                if (rowIdx != null) typeArgs["row"] = rowIdx.Value.ToString();
                if (elIdx != null) typeArgs["index"] = elIdx.Value.ToString();

                return new ToolCallStep
                {
                    ToolName = "type",
                    Args = typeArgs,
                    Comment = $"在输入框输入「{valM.Groups["val"].Value}」" +
                              (rowIdx != null ? $"（第{rowIdx.Value + 1}行）" : "") +
                              (elIdx != null ? $"（第{elIdx.Value + 1}个）" : ""),
                    RawLine = line
                };
            }
        }

        // ── 4. 点击操作解析 ──
        // ★ 修复：旧正则用 .*? 惰性匹配第一个 Name=，链式
        //   `GetByRole(Row, Name="A").GetByRole(Button, Name="编辑").ClickAsync()`
        //   会错取 "A"。现改为从右向左取最靠近 .ClickAsync 的定位源。
        int clickIdx = line.IndexOf(".ClickAsync", StringComparison.Ordinal);
        if (clickIdx > 0)
        {
            string head = line[..clickIdx];
            var (rowIdx, elIdx) = ExtractNthIndices(head);
            string? btnText = LastMatch(head, @"GetByText\(([""'])(?<v>[^""']+)\1\)")
                             ?? LastMatch(head, @"Name\s*=\s*[""'](?<v>[^""']+)[""']")
                             ?? LastMatch(head, @"GetByLabel\(([""'])(?<v>[^""']+)\1\)");

            if (btnText != null)
            {
                // 点击"导出/下载"语义化转为 export_file
                if (isExportKeyword)
                {
                    return new ToolCallStep
                    {
                        ToolName = "export_file",
                        Args = new() { ["text"] = btnText },
                        Comment = $"执行导出操作: {btnText}",
                        RawLine = line
                    };
                }

                var textArgs = new Dictionary<string, string> { ["text"] = btnText };
                if (rowIdx != null) textArgs["row"] = rowIdx.Value.ToString();
                if (elIdx != null) textArgs["index"] = elIdx.Value.ToString();

                return new ToolCallStep
                {
                    ToolName = "click_by_text",
                    Args = textArgs,
                    Comment = $"点击「{btnText}」" +
                              (rowIdx != null ? $"（第{rowIdx.Value + 1}行）" : "") +
                              (elIdx != null ? $"（第{elIdx.Value + 1}个）" : ""),
                    RawLine = line
                };
            }

            // GetByPlaceholder("...").ClickAsync()（Element UI el-select 下拉展开：
            // 点击的就是输入框本身）→ click + placeholder: 前缀选择器。
            // ★ 2026-10-16 e2e 实录：缺此分支时该行 TryParsePlaywrightLine 返回 null 被
            //   静默丢弃 → 回放跳过"展开下拉"直接点选项 → 选项未展开必失败。
            //   回归守护：verify-rowindex T22.1/T22.2。
            var clickPh = LastMatch(head, @"GetByPlaceholder\(([""'])(?<v>[^""']+)\1\)");
            if (clickPh != null)
            {
                var phArgs = new Dictionary<string, string> { ["selector"] = $"placeholder:{clickPh}" };
                if (rowIdx != null) phArgs["row"] = rowIdx.Value.ToString();
                if (elIdx != null) phArgs["index"] = elIdx.Value.ToString();

                return new ToolCallStep
                {
                    ToolName = "click",
                    Args = phArgs,
                    Comment = $"点击输入框: {clickPh}" +
                              (rowIdx != null ? $"（第{rowIdx.Value + 1}行）" : "") +
                              (elIdx != null ? $"（第{elIdx.Value + 1}个）" : ""),
                    RawLine = line
                };
            }

            // ★ 2026-10-31：`GetByRole(<Role>)` 且**没有 Name** 的点击。
            //
            // 典型就是 Element UI 的「图标按钮」—— 圆形 + 号：
            //   <button class="el-button el-button--primary el-button--small is-circle"><i class="el-icon-plus"/></button>
            // 文本为空，codegen 只能写成：
            //   ...ContentFrame.GetByRole(AriaRole.Button).Filter(new() { HasTextRegex = new Regex("^$") }).ClickAsync()
            //
            // 旧实现只会从 GetByText / Name= / GetByLabel 取文本，这条全都不命中，
            // 落到下面 locSel 分支时 `Locator("iframe[name=\"…\"]")` 带转义引号也匹配不上，
            // 于是整行 **return null 被静默丢弃** —— 用例少做一件事（少点那个 +），
            // 后面的「点击 wincc」自然找不到（弹窗根本没打开），用户看到的是
            // 「无法点击 + 按钮，反而点了 + 添加标签」。
            //
            // 实测证据：Recordings/codegen_20261030_214109.cs 里这行存在，但产出的 14 个步骤
            // 逐一比对后发现它没有对应步骤，后续步骤整体前移一位。
            //
            // 现在：把 role 映射成等价的 CSS，生成一条真实步骤，并在备注里写明
            // "无文本/图标按钮"，让回放与对账都能看见，而不是假装这步不存在。
            var roleName = LastMatch(head, @"GetByRole\(\s*(?:AriaRole\.)?(?<v>[A-Za-z]+)");
            if (roleName != null && !head.Contains("Name =", StringComparison.Ordinal))
            {
                var roleSel = RoleToCss(roleName);
                // HasTextRegex("^X$") → :text-is("X")（精确文本）。
                // ★ 注意不能走 LastMatch：它对空捕获组会跳过去、返回引号本身
                //   （`^$` 的组为空 → 退而取 `"` → 变成 :text-is("")）。
                //   空文本（图标按钮）就是**没有**文本约束，必须保持 null。
                string? textRegex = null;
                var trx = Regex.Match(head,
                    @"HasTextRegex\s*=\s*new Regex\(\s*[""']\^(?<t>.*?)\$[""']\s*\)");
                if (trx.Success && trx.Groups["t"].Value.Length > 0)
                    textRegex = trx.Groups["t"].Value;

                if (textRegex != null)
                    roleSel += $":text-is(\"{textRegex}\")";

                var roleArgs = new Dictionary<string, string> { ["selector"] = roleSel };
                if (rowIdx != null) roleArgs["row"] = rowIdx.Value.ToString();
                if (elIdx != null) roleArgs["index"] = elIdx.Value.ToString();

                return new ToolCallStep
                {
                    ToolName = "click",
                    Args = roleArgs,
                    Comment = textRegex == null
                        ? $"点击 {roleName}（图标按钮：录制未记录文本/属性，回放按第{(elIdx ?? 0) + 1}个匹配）"
                        : $"点击 {roleName}（文本={textRegex}）",
                    RawLine = line
                };
            }

            // Locator("...").ClickAsync（.Filter(HasText) 合并进选择器，防点错菜单）
            var locSel = LastMatch(head, @"Locator\(([""'])(?<v>[^""']+)\1\)");
            if (locSel != null)
                locSel = MergeFilterIntoSelector(locSel, head);
            if (locSel != null)
            {
                if (isExportKeyword)
                {
                    return new ToolCallStep
                    {
                        ToolName = "export_file",
                        Args = new() { ["text"] = "导出" },
                        Comment = $"执行导出操作: {locSel}",
                        RawLine = line
                    };
                }

                var textInSel = Regex.Match(locSel, @":has-text\([""']([^""']+)[""']\)");
                if (textInSel.Success)
                {
                    return new ToolCallStep
                    {
                        ToolName = "click_by_text",
                        Args = new() { ["text"] = textInSel.Groups[1].Value },
                        Comment = $"点击包含文字的元素: {textInSel.Groups[1].Value}",
                        RawLine = line
                    };
                }

                var clickArgs = new Dictionary<string, string> { ["selector"] = locSel };
                if (rowIdx != null) clickArgs["row"] = rowIdx.Value.ToString();
                if (elIdx != null) clickArgs["index"] = elIdx.Value.ToString();

                return new ToolCallStep
                {
                    ToolName = "click",
                    Args = clickArgs,
                    Comment = $"点击元素: {locSel}" +
                              (rowIdx != null ? $"（第{rowIdx.Value + 1}行）" : "") +
                              (elIdx != null ? $"（第{elIdx.Value + 1}个）" : ""),
                    RawLine = line
                };
            }
        }

        // ── 5. 导航与加载状态 ──
        var navMatch = Regex.Match(line, @"GotoAsync\([""'](?<url>[^""']+)[""']");
        if (navMatch.Success)
        {
            return new ToolCallStep
            {
                ToolName = "navigate",
                Args = new() { ["url"] = navMatch.Groups["url"].Value },
                Comment = $"导航到 {navMatch.Groups["url"].Value}",
                RawLine = line
            };
        }

        var waitMatch = Regex.Match(line, @"WaitForURL.*?[""'](?<url>[^""']+)[""']");
        if (waitMatch.Success)
        {
            return new ToolCallStep
            {
                ToolName = "wait_for_load_state",
                Args = new() { ["state"] = "networkidle" },
                Comment = "等待页面加载完成",
                RawLine = line
            };
        }

        // WaitForLoadStateAsync() 无参 → networkidle 等待
        if (line.Contains("WaitForLoadStateAsync"))
        {
            return new ToolCallStep
            {
                ToolName = "wait_for_load_state",
                Args = new() { ["state"] = "networkidle" },
                Comment = "等待页面加载完成",
                RawLine = line
            };
        }

        // ── 6. 下拉框选择 ──
        var selectMatch = Regex.Match(line, @"Locator\([""'](?<sel>[^""']+)[""']\).*?SelectOptionAsync\([""'](?<val>[^""']+)[""']");
        if (selectMatch.Success)
        {
            return new ToolCallStep
            {
                ToolName = "select_option",
                Args = new()
                {
                    ["selector"] = selectMatch.Groups["sel"].Value,
                    ["value"] = selectMatch.Groups["val"].Value
                },
                Comment = $"选择下拉选项: {selectMatch.Groups["val"].Value}",
                RawLine = line
            };
        }

        // ── 7. 纯 Iframe 切换识别（仅定义行） ──
        if (frameSelector != null && !line.Contains("Async"))
        {
            return new ToolCallStep
            {
                ToolName = "switch_to_iframe",
                Args = new() { ["selector"] = NormalizeFrameSelector(frameSelector) ?? "iframe" },
                Comment = "切换到 Iframe 上下文",
                RawLine = line
            };
        }

        // ── 8. 新增语法覆盖（旧版完全丢失，回放时步骤消失）──
        // 8.1 Check / Uncheck（带行/列索引，弹窗表格同行构复选框）
        var checkIdx = line.IndexOf(".CheckAsync", StringComparison.Ordinal);
        if (checkIdx > 0)
        {
            var sel = LastMatch(line[..checkIdx], @"Locator\(([""'])(?<v>[^""']+)\1\)")
                      ?? LastMatch(line[..checkIdx], @"GetByLabel\(([""'])(?<v>[^""']+)\1\)");
            if (sel != null)
            {
                var (cr, ci) = ExtractNthIndices(line[..checkIdx]);
                var checkArgs = new Dictionary<string, string> { ["selector"] = sel };
                if (cr != null) checkArgs["row"] = cr.Value.ToString();
                if (ci != null) checkArgs["index"] = ci.Value.ToString();
                return new ToolCallStep
                {
                    ToolName = "check",
                    Args = checkArgs,
                    Comment = $"勾选 {sel}",
                    RawLine = line
                };
            }
        }

        var uncheckIdx = line.IndexOf(".UncheckAsync", StringComparison.Ordinal);
        if (uncheckIdx > 0)
        {
            var sel = LastMatch(line[..uncheckIdx], @"Locator\(([""'])(?<v>[^""']+)\1\)")
                      ?? LastMatch(line[..uncheckIdx], @"GetByLabel\(([""'])(?<v>[^""']+)\1\)");
            if (sel != null)
            {
                var (ur, ui) = ExtractNthIndices(line[..uncheckIdx]);
                var uncheckArgs = new Dictionary<string, string> { ["selector"] = sel };
                if (ur != null) uncheckArgs["row"] = ur.Value.ToString();
                if (ui != null) uncheckArgs["index"] = ui.Value.ToString();
                return new ToolCallStep
                {
                    ToolName = "uncheck",
                    Args = uncheckArgs,
                    Comment = $"取消勾选 {sel}",
                    RawLine = line
                };
            }
        }

        // 8.2 双击
        var dblIdx = line.IndexOf(".DblClickAsync", StringComparison.Ordinal);
        if (dblIdx > 0)
        {
            var sel = LastMatch(line[..dblIdx], @"Locator\(([""'])(?<v>[^""']+)\1\)");
            var txt = LastMatch(line[..dblIdx], @"GetByText\(([""'])(?<v>[^""']+)\1\)");
            if (sel != null || txt != null)
                return new ToolCallStep
                {
                    ToolName = "double_click",
                    Args = new() { ["selector"] = sel ?? $"text={txt}" },
                    Comment = $"双击 {sel ?? txt}",
                    RawLine = line
                };
        }

        // 8.3 键盘按键（元素 .PressAsync 或 page.Keyboard.PressAsync）
        var pressM = Regex.Match(line,
            @"(?:Locator\(([""'])(?<sel>[^""']+)\1\)|Keyboard)\.PressAsync\([""'](?<key>[^""']+)[""']");
        if (pressM.Success)
        {
            var args = new Dictionary<string, string> { ["key"] = pressM.Groups["key"].Value };
            if (pressM.Groups["sel"].Success)
                args["selector"] = pressM.Groups["sel"].Value;
            return new ToolCallStep
            {
                ToolName = "press_key",
                Args = args,
                Comment = $"按键 {pressM.Groups["key"].Value}",
                RawLine = line
            };
        }

        // 8.4 获取属性
        var attrM = Regex.Match(line,
            @"(?:Locator\(([""'])(?<sel>[^""']+)\1\)|GetByText\(([""'])(?<txt>[^""']+)\1\)).*?GetAttributeAsync\([""'](?<attr>[^""']+)[""']");
        if (attrM.Success)
        {
            return new ToolCallStep
            {
                ToolName = "get_attribute",
                Args = new()
                {
                    ["selector"] = attrM.Groups["sel"].Success
                        ? attrM.Groups["sel"].Value
                        : $"text={attrM.Groups["txt"].Value}",
                    ["attribute"] = attrM.Groups["attr"].Value
                },
                Comment = $"获取属性 {attrM.Groups["attr"].Value}",
                RawLine = line
            };
        }

        // 8.5 文件上传
        var uploadM = Regex.Match(line,
            @"Locator\(([""'])(?<sel>[^""']+)\1\).*?SetInputFilesAsync\([""'](?<path>[^""']+)[""']");
        if (uploadM.Success)
        {
            return new ToolCallStep
            {
                ToolName = "set_input_files",
                Args = new()
                {
                    ["selector"] = uploadM.Groups["sel"].Value,
                    ["path"] = uploadM.Groups["path"].Value
                },
                Comment = $"上传文件 {uploadM.Groups["path"].Value}",
                RawLine = line
            };
        }

        return null;
    }


    // 把 Playwright label/placeholder 转为 CSS selector
    private static string ConvertToSelector(string hint, string fullLine)
    {
        if (fullLine.Contains("GetByLabel"))
            return $"label:has-text(\"{hint}\") + .el-form-item__content input, " +
                   $"[aria-label=\"{hint}\"]";
        if (fullLine.Contains("GetByPlaceholder"))
            return $"[placeholder*=\"{hint}\"]";
        if (fullLine.Contains(".el-input"))
            return ".el-input__inner";
        return hint;
    }


    // AI 增强：分析录制代码 + 页面结构
    public async Task<List<ToolCallStep>> AiEnhanceCodeAsync(
        string csharpCode, string pageHtml,
        string testGoal, CancellationToken ct)
    {
        _agentService = _agentFactory.CreateGeneralAgent("CodegenAgent", "你是 Playwright 自动化测试专家，请根据提供的上下文，生成优化后的测试步骤");

        // 从提示词服务读取模板，支持用户修改
        var promptTemplate = _promptService.GetPrompt("enhance");

        var parsedSteps = ParseGeneratedCode(csharpCode);

        var stepSummary = BuildStepSummary(parsedSteps);
        var htmlDigest = ExtractKeyHtmlElements(pageHtml);
        var systemArchDesc = _promptService.GetPrompt("systemarch");


        // 替换占位符，全部是运行时数据
        var prompt = promptTemplate
            .Replace("{{TEST_GOAL}}", testGoal)
            .Replace("{{RAW_CODE}}", csharpCode)
            .Replace("{{STEP_SUMMARY}}", stepSummary)
            .Replace("{{HTML_DIGEST}}", htmlDigest)
            .Replace("{{SYSTEM_ARCH}}", systemArchDesc);


        var json = await _agentService.SendAsync(prompt);

        var steps = ParseAiJsonSteps(json);

        // 后处理：从 JSON 规则驱动，不硬编码
        return PostProcessSteps(steps, parsedSteps);
    }

    // 后处理：补全 AI 可能遗漏的规则
    private List<ToolCallStep> PostProcessSteps(
    List<ToolCallStep> aiSteps,
    List<ToolCallStep> originalParsed)
    {
        // 1. 加载动态规则
        var rulesJson = _promptService.GetPrompt("postrule");
        var rules = ParsePostRules(rulesJson);

        // 2. ── 帧上下文校正（替代旧规则 B/C 的"盲目插入 switch_to_iframe index=0"）──
        //    有录制证据才补 switch（用归一化稳定选择器）、AI 冗余切换去重、无证据不插。
        //    旧行为对每个内容操作无脑插 index=0：既会把主页面操作带进 iframe 死循环，
        //    又会在 AI 已切过的情况下反复插——即用户报的"后处理一直加 iframe 逻辑"。
        var frameRule = rules.FirstOrDefault(r => r.Name == "auto_switch_iframe_before_content");
        var menuRule = rules.FirstOrDefault(r => r.Name == "auto_switch_main_before_menu");
        var menuTexts = menuRule is { Enabled: true } ? menuRule.MenuTexts : new List<string>();
        if (frameRule is { Enabled: true })
            aiSteps = MergeFrameContext(aiSteps, originalParsed, menuTexts);

        var result = new List<ToolCallStep>();

        for (int i = 0; i < aiSteps.Count; i++)
        {
            var step = aiSteps[i];

            // ── 核心规则 A：点击“导出/下载”自动转为 export_file 工具 ──
            if (step.ToolName == "click_by_text" && step.Args.TryGetValue("text", out var btnText))
            {
                if (btnText.Contains("导出") || btnText.Contains("下载") ||
                    btnText.ToLower().Contains("export") || btnText.ToLower().Contains("download"))
                {
                    step.ToolName = "export_file";
                    step.Comment = $"[自动增强] 捕获并保存导出文件: {btnText}";
                    // 注意：export_file 内部逻辑通常由 PlaywrightTools 处理下载流
                }
            }

            // 添加当前步骤
            result.Add(step);

            // ── 核心规则 D：新建/编辑后插入 wait_for_modal ──
            var modalRule = rules.FirstOrDefault(r => r.Name == "auto_wait_modal_after_new" && r.Enabled);
            if (modalRule != null && step.ToolName == "click_by_text" &&
                step.Args.TryGetValue("text", out var clickText) &&
                modalRule.TriggerTexts.Contains(clickText))
            {
                bool nextIsModal = (i + 1 < aiSteps.Count && aiSteps[i + 1].ToolName == "wait_for_modal");
                if (!nextIsModal)
                {
                    result.Add(CloneStep(modalRule.InsertAfter ?? new ToolCallStep
                    {
                        ToolName = "wait_for_modal",
                        Comment = "等待弹窗响应"
                    }));
                }
            }
        }

        // ── 核心规则 E：末尾强制截图 ──
        var screenshotRule = rules.FirstOrDefault(r => r.Name == "auto_screenshot_at_end" && r.Enabled);
        if (screenshotRule != null && !result.Any(s => s.ToolName == "screenshot"))
        {
            result.Add(new ToolCallStep
            {
                ToolName = "screenshot",
                Args = new Dictionary<string, string>(),
                Comment = "录制结束自动截图"
            });
        }

        return result;
    }



    // 解析 JSON 规则配置
    private static List<PostRule> ParsePostRules(string json)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var rulesArray = doc.RootElement.GetProperty("rules");
            var rules = new List<PostRule>();

            foreach (var el in rulesArray.EnumerateArray())
            {
                var rule = new PostRule
                {
                    Name = el.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
                    Desc = el.TryGetProperty("desc", out var d) ? d.GetString() ?? "" : "",
                    Enabled = !el.TryGetProperty("enabled", out var e) || e.GetBoolean()
                };

                if (el.TryGetProperty("triggerTools", out var tt))
                    rule.TriggerTools = tt.EnumerateArray()
                        .Select(x => x.GetString() ?? "").ToList();

                if (el.TryGetProperty("triggerTexts", out var tText))
                    rule.TriggerTexts = tText.EnumerateArray()
                        .Select(x => x.GetString() ?? "").ToList();

                if (el.TryGetProperty("menuTexts", out var mt))
                    rule.MenuTexts = mt.EnumerateArray()
                        .Select(x => x.GetString() ?? "").ToList();

                if (el.TryGetProperty("insertBefore", out var ib))
                    rule.InsertBefore = ParseStep(ib);

                if (el.TryGetProperty("insertAfter", out var ia))
                    rule.InsertAfter = ParseStep(ia);

                rules.Add(rule);
            }
            return rules;
        }
        catch { return new List<PostRule>(); }
    }

    private static ToolCallStep ParseStep(System.Text.Json.JsonElement el)
    {
        var step = new ToolCallStep
        {
            ToolName = el.TryGetProperty("tool", out var t) ? t.GetString() ?? "" : "",
            Comment = el.TryGetProperty("comment", out var c) ? c.GetString() ?? "" : ""
        };
        if (el.TryGetProperty("args", out var args))
            foreach (var arg in args.EnumerateObject())
                step.Args[arg.Name] = arg.Value.ToString();
        return step;
    }

    private static ToolCallStep CloneStep(ToolCallStep src) => new()
    {
        ToolName = src.ToolName,
        Args = new Dictionary<string, string>(src.Args),
        Comment = src.Comment
    };

    // 规则数据类
    private class PostRule
    {
        public string Name { get; set; } = "";
        public string Desc { get; set; } = "";
        public bool Enabled { get; set; } = true;
        public List<string> TriggerTools { get; set; } = new();
        public List<string> TriggerTexts { get; set; } = new();
        public List<string> MenuTexts { get; set; } = new();
        public ToolCallStep? InsertBefore { get; set; }
        public ToolCallStep? InsertAfter { get; set; }
    }

    // 把解析的步骤列表转为自然语言摘要给 AI 看
    private static string BuildStepSummary(List<ToolCallStep> steps)
    {
        if (!steps.Any()) return "（无法解析录制步骤）";

        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < steps.Count; i++)
        {
            var s = steps[i];
            var argsText = string.Join("，",
                s.Args.Select(kv => $"{kv.Key}=\'{kv.Value}\'"));

            sb.AppendLine($"{i + 1}. [{s.ToolName}] {argsText}  // {s.Comment}");
        }
        return sb.ToString();
    }

    // 从 HTML 提取关键元素（按钮、输入框、弹窗标题）
    private static string ExtractKeyHtmlElements(string html)
    {
        if (string.IsNullOrEmpty(html)) return "（无 HTML）";

        var sb = new System.Text.StringBuilder();
        var doc = new System.Text.StringBuilder();

        try
        {
            // 提取所有按钮文字
            var btnMatches = System.Text.RegularExpressions.Regex
                .Matches(html, @"<button[^>]*class=""[^""]*el-button[^""]*""[^>]*>.*?<span>([^<]+)</span>",
                    System.Text.RegularExpressions.RegexOptions.Singleline);
            if (btnMatches.Count > 0)
            {
                sb.AppendLine("【按钮】");
                foreach (System.Text.RegularExpressions.Match m in btnMatches)
                    sb.AppendLine($"  - el-button: \"{m.Groups[1].Value.Trim()}\"");
            }

            // 提取所有 el-link 文字
            var linkMatches = System.Text.RegularExpressions.Regex
                .Matches(html, @"<a[^>]*class=""[^""]*el-link[^""]*""[^>]*>.*?<span[^>]*>([^<]+)</span>",
                    System.Text.RegularExpressions.RegexOptions.Singleline);
            if (linkMatches.Count > 0)
            {
                sb.AppendLine("【链接（表格操作）】");
                foreach (System.Text.RegularExpressions.Match m in linkMatches)
                    sb.AppendLine($"  - el-link: \"{m.Groups[1].Value.Trim()}\"");
            }

            // 提取弹窗标题
            var dialogMatches = System.Text.RegularExpressions.Regex
                .Matches(html, @"<span class=""el-dialog__title"">([^<]+)</span>",
                    System.Text.RegularExpressions.RegexOptions.Singleline);
            if (dialogMatches.Count > 0)
            {
                sb.AppendLine("【弹窗标题】");
                foreach (System.Text.RegularExpressions.Match m in dialogMatches)
                    sb.AppendLine($"  - dialog: \"{m.Groups[1].Value.Trim()}\"");
            }

            // 提取输入框 placeholder
            var inputMatches = System.Text.RegularExpressions.Regex
                .Matches(html, @"<input[^>]*class=""el-input__inner""[^>]*placeholder=""([^""]+)""",
                    System.Text.RegularExpressions.RegexOptions.Singleline);
            if (inputMatches.Count > 0)
            {
                sb.AppendLine("【输入框】");
                foreach (System.Text.RegularExpressions.Match m in inputMatches)
                    sb.AppendLine($"  - el-input__inner: placeholder=\"{m.Groups[1].Value.Trim()}\"");
            }

            // 提取表格列头
            var thMatches = System.Text.RegularExpressions.Regex
                .Matches(html, @"<div class=""cell""><span>([^<]+)</span></div>",
                    System.Text.RegularExpressions.RegexOptions.Singleline);
            if (thMatches.Count > 0)
            {
                sb.AppendLine("【表格列】");
                foreach (System.Text.RegularExpressions.Match m in thMatches)
                    sb.AppendLine($"  - 列名: \"{m.Groups[1].Value.Trim()}\"");
            }

            // 提取 label
            var labelMatches = System.Text.RegularExpressions.Regex
                .Matches(html, @"<label[^>]*for=""([^""]+)""[^>]*>([^<]+)</label>",
                    System.Text.RegularExpressions.RegexOptions.Singleline);
            if (labelMatches.Count > 0)
            {
                sb.AppendLine("【表单标签】");
                foreach (System.Text.RegularExpressions.Match m in labelMatches)
                    sb.AppendLine($"  - for=\"{m.Groups[1].Value.Trim()}\": {m.Groups[2].Value.Trim()}");
            }
        }
        catch { /* 解析失败时降级 */ }

        var result = sb.ToString();
        return string.IsNullOrEmpty(result)
            ? "（未提取到关键元素，HTML 结构可能不标准）"
            : result;
    }

    private static bool IsTopLevelMenu(string text) =>
        new[] {
        "系统概览", "数据查询", "采集配置", "发布配置",
        "报警管理", "日志管理", "设备管理", "系统管理",
        "个人中心", "配置中心", "超级管理员"
        }.Contains(text);

    private static bool IsTopLevelMenuAction(ToolCallStep step) =>
        step.ToolName == "click_by_text" &&
        step.Args.TryGetValue("text", out var t) &&
        IsTopLevelMenu(t);

    private List<ToolCallStep> ParseAiJsonSteps(string json)
    {
        var steps = new List<ToolCallStep>();
        try
        {
            json = System.Text.RegularExpressions.Regex
                .Replace(json, @"```json\s*|```", "").Trim();
            int s = json.IndexOf('['), e = json.LastIndexOf(']');
            if (s < 0 || e < 0) return steps;
            json = json[s..(e + 1)];

            using var doc = System.Text.Json.JsonDocument.Parse(json);
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                var step = new ToolCallStep
                {
                    ToolName = el.TryGetProperty("tool", out var t) ? t.GetString() ?? "" : "",
                    Comment = el.TryGetProperty("comment", out var c) ? c.GetString() ?? "" : "",
                    IsAssertion = el.TryGetProperty("tool", out var tt) && tt.GetString() == "assert"
                };

                if (el.TryGetProperty("args", out var args))
                {
                    foreach (var arg in args.EnumerateObject())
                    {
                        // 直接使用 ToString()，安全且符合预期
                        step.Args[arg.Name] = arg.Value.ToString();
                    }
                }

                if (!string.IsNullOrEmpty(step.ToolName))
                    steps.Add(step);
            }
        }
        catch (Exception ex)
        {
            _logService.AddLog("ParseAiJsonSteps", $@"{ex.Message}", "error");
        }
        return steps;
    }

    #endregion

    #region c#

    public string GenerateCsharpExecutionCode(
        IEnumerable<ToolCallStep> steps,
        string targetUrl,
        string username = "",
        string password = "")
    {
        var stepList = steps.ToList();
        var sb = new StringBuilder();

        // ── 文件头 ──
        sb.AppendLine("// ════════════════════════════════════════════════════════════");
        sb.AppendLine("// TestStudio Codegen — 自动生成 Playwright C# 执行脚本");
        sb.AppendLine($"// 生成时间: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"// 目标 URL : {targetUrl}");
        sb.AppendLine($"// 步骤数量 : {stepList.Count}");
        sb.AppendLine("// ════════════════════════════════════════════════════════════");
        sb.AppendLine();
        sb.AppendLine("using Microsoft.Playwright;");
        sb.AppendLine("using System;");
        sb.AppendLine("using System.Linq;");
        sb.AppendLine("using System.Threading.Tasks;");
        sb.AppendLine();
        sb.AppendLine("// ── 连接到已打开的浏览器（CDP 模式）────────────────────────");
        sb.AppendLine("var playwright = await Playwright.CreateAsync();");
        sb.AppendLine("var browser    = await playwright.Chromium.ConnectOverCDPAsync(\"http://127.0.0.1:9222\");");
        sb.AppendLine("var context    = browser.Contexts[0];");
        sb.AppendLine("var page       = context.Pages.FirstOrDefault()");
        sb.AppendLine("                 ?? await context.NewPageAsync();");
        sb.AppendLine();
        sb.AppendLine("// iframe 追踪（switch_to_iframe 会更新此变量）");
        sb.AppendLine("IFrameLocator? frame = null;");
        sb.AppendLine();

        // ── 登录流程（仅当提供凭据时生成）────────────────────────────
        if (!string.IsNullOrEmpty(username) && !string.IsNullOrEmpty(password))
        {
            sb.AppendLine("// ── 登录 ");
            sb.AppendLine($"await page.GotoAsync(\"{Escape(targetUrl)}\");");
            sb.AppendLine("try");
            sb.AppendLine("{");
            sb.AppendLine("    await page.WaitForSelectorAsync(\"[placeholder='请输入登录名']\",");
            sb.AppendLine("        new WaitForSelectorOptions { Timeout = 5_000 });");
            sb.AppendLine($"    await page.FillAsync(\"[placeholder='请输入登录名']\", \"{Escape(username)}\");");
            sb.AppendLine($"    await page.FillAsync(\"[placeholder='请输入密码']\",  \"{Escape(password)}\");");
            sb.AppendLine("    await page.ClickAsync(\"button:has-text('登录')\");");
            sb.AppendLine("    await page.WaitForLoadStateAsync(LoadState.NetworkIdle,");
            sb.AppendLine("        new() { Timeout = 30_000 });");
            sb.AppendLine("    Console.WriteLine(\"✅ 登录成功\");");
            sb.AppendLine("}");
            sb.AppendLine("catch { Console.WriteLine(\"ℹ️  已登录，跳过登录步骤\"); }");
            sb.AppendLine();
        }

        // ── 步骤执行 
        sb.AppendLine($"Console.WriteLine(\"开始执行 {stepList.Count} 个录制步骤...\");");
        sb.AppendLine();

        for (int i = 0; i < stepList.Count; i++)
        {
            var step = stepList[i];
            string label = string.IsNullOrEmpty(step.Comment) ? step.ToolName : step.Comment;

            sb.AppendLine($"// ── 步骤 {i + 1}/{stepList.Count}: {label}");
            sb.AppendLine($"Console.WriteLine(\"[{i + 1}/{stepList.Count}] {Escape(label)}\");");
            sb.AppendLine("try");
            sb.AppendLine("{");
            string body = GenerateSingleStepCode(step);
            // 每行缩进4格
            foreach (var line in body.Split('\n'))
                sb.AppendLine("    " + line.TrimEnd('\r'));
            sb.AppendLine("}");
            sb.AppendLine($"catch (Exception ex{i + 1})");
            sb.AppendLine($"{{ Console.WriteLine($\"❌ 步骤 {i + 1} 失败: {{ex{i + 1}.Message}}\"); }}");
            sb.AppendLine();
        }

        sb.AppendLine("Console.WriteLine(\"✅ 所有步骤执行完成！\");");

        return sb.ToString();
    }

    // ── 单步代码生成 
    private string GenerateSingleStepCode(ToolCallStep step)
    {
        var a = step.Args ?? new Dictionary<string, string>();
        string G(string k, string def = "") => a.TryGetValue(k, out var v) ? v : def;

        switch (step.ToolName)
        {
            case "export_file":
                string btnText = Escape(G("text", "导出"));
                return "// ── 捕获下载流 ──\n"
                     + "var downloadTask = page.WaitForDownloadAsync();\n"
                     + $"await (frame != null ? frame.GetByText(\"{btnText}\").First.ClickAsync() : page.GetByText(\"{btnText}\").First.ClickAsync());\n"
                     + "var download = await downloadTask;\n"
                     + "var path = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, \"TestStudio\", \"Downloads\", download.SuggestedFilename);\n"
                     + "await download.SaveAsAsync(path);\n"
                     + $"Console.WriteLine($\"✅ 文件已导出并保存至: {{path}}\");";
            case "navigate":
                return $"await page.GotoAsync(\"{Escape(G("url", ""))}\",\n"
                     + "    new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 30_000 });\n"
                     + "await page.WaitForLoadStateAsync(LoadState.NetworkIdle, new() { Timeout = 20_000 });";

            case "click_by_text":
                string cText = Escape(G("text"));
                return $"await (frame != null\n"
                     + $"    ? frame.GetByText(\"{cText}\").First.ClickAsync()\n"
                     + $"    : page.GetByText(\"{cText}\").First.ClickAsync());";

            case "click":
                string cSel = Escape(G("selector"));
                return $"await (frame != null\n"
                     + $"    ? frame.Locator(\"{cSel}\").ClickAsync()\n"
                     + $"    : page.Locator(\"{cSel}\").ClickAsync());";

            case "force_click":
                string fcSel = Escape(G("selector"));
                return $"await (frame != null\n"
                     + $"    ? frame.Locator(\"{fcSel}\").ClickAsync(new LocatorClickOptions {{ Force = true }})\n"
                     + $"    : page.Locator(\"{fcSel}\").ClickAsync(new LocatorClickOptions {{ Force = true }}));";

            case "js_click":
                return $"await page.EvaluateAsync(\"document.querySelector('{Escape(G("selector"))}').click()\");";

            case "type":
            case "fill":
                string tSel = Escape(G("selector", ".el-input__inner"));
                string tText = Escape(G("text"));
                return $"await (frame != null\n"
                     + $"    ? frame.Locator(\"{tSel}\").FillAsync(\"{tText}\")\n"
                     + $"    : page.Locator(\"{tSel}\").FillAsync(\"{tText}\"));";

            case "switch_to_iframe":
                string iSel = G("selector", "");
                string iIdx = G("index", "0");
                if (!string.IsNullOrEmpty(iSel))
                    return $"frame = page.FrameLocator(\"{Escape(iSel)}\");\n"
                         + "Console.WriteLine(\"→ 已切换到 iframe\");";
                return $"frame = page.FrameLocator(\"iframe\").Nth({iIdx});\n"
                     + "Console.WriteLine(\"→ 已切换到 iframe[" + iIdx + "]\");";

            case "switch_to_main_frame":
                return "frame = null;\n"
                     + "Console.WriteLine(\"← 已切换回主页面\");";

            case "wait_for_modal":
                string mTitle = Escape(G("title", ""));
                string mSel = string.IsNullOrEmpty(mTitle)
                    ? ".el-dialog" : $".el-dialog:has-text(\"{mTitle}\")";
                return $"await page.WaitForSelectorAsync(\"{mSel}\",\n"
                     + "    new WaitForSelectorOptions { State = WaitForSelectorState.Visible, Timeout = 30_000 });";

            case "wait_for_load_state":
                string ls = G("state", "networkidle") switch
                {
                    "networkidle" => "LoadState.NetworkIdle",
                    "domcontentloaded" => "LoadState.DOMContentLoaded",
                    "load" => "LoadState.Load",
                    _ => "LoadState.NetworkIdle"
                };
                return $"await page.WaitForLoadStateAsync({ls},\n"
                     + "    new() { Timeout = 30_000 });";

            case "wait_for_selector":
                string wSel = Escape(G("selector"));
                string wState = CapFirst(G("state", "Visible"));
                return $"await page.WaitForSelectorAsync(\"{wSel}\",\n"
                     + $"    new WaitForSelectorOptions {{ State = WaitForSelectorState.{wState}, Timeout = 30_000 }});";

            case "wait_for_timeout":
                string ms = G("ms", G("timeout", "1000"));
                return $"await Task.Delay({ms});";

            case "screenshot":
                string sPath = G("path", $"screenshot_{DateTime.Now:HHmmss}.png");
                return $"await page.ScreenshotAsync(new PageScreenshotOptions\n"
                     + $"    {{ Path = \"{Escape(sPath)}\", FullPage = true, Type = ScreenshotType.Png }});";

            case "assert":
                string aSel = Escape(G("selector", "body"));
                string aExpected = Escape(G("expected", ""));
                string aType = G("type", "contains");
                string assertExpr = aType == "contains"
                    ? $"if (!__assertText.Contains(\"{aExpected}\"))"
                    : $"if (__assertText.Trim() != \"{aExpected}\")";
                return $"var __assertText = await page.Locator(\"{aSel}\").InnerTextAsync();\n"
                     + $"{assertExpr}\n"
                     + $"    throw new Exception($\"断言失败: 期望 '{aExpected}', 实际 '{{__assertText}}'\");";

            case "get_text":
                string gSel = Escape(G("selector"));
                string gVar = "txtResult_" + Math.Abs(gSel.GetHashCode() % 10000);
                return $"var {gVar} = await page.Locator(\"{gSel}\").InnerTextAsync();\n"
                     + $"Console.WriteLine($\"获取文本: {{{gVar}}}\");";

            case "select_option":
                string soSel = Escape(G("selector"));
                string soVal = Escape(G("value", G("label", "")));
                return $"await page.Locator(\"{soSel}\").SelectOptionAsync(\"{soVal}\");";

            case "hover":
                return $"await page.Locator(\"{Escape(G("selector"))}\").HoverAsync();";

            case "scroll_into_view":
                return $"await page.Locator(\"{Escape(G("selector"))}\").ScrollIntoViewIfNeededAsync();";

            case "evaluate":
                return $"await page.EvaluateAsync(\"{Escape(G("expression"))}\");";

            default:
                return $"// ⚠️ 未知工具: {step.ToolName}\n"
                     + $"// 参数: {JsonConvert.SerializeObject(step.Args)}";
        }
    }

    private static string Escape(string s) =>
        s.Replace("\\", "\\\\")
         .Replace("\"", "\\\"")
         .Replace("\n", "\\n")
         .Replace("\r", "");

    private static string CapFirst(string s) =>
        string.IsNullOrEmpty(s) ? s : char.ToUpper(s[0]) + s[1..].ToLower();

    #endregion

    #region js

    public string GenerateJavascriptExecutionCode(
    IEnumerable<ToolCallStep> steps,
    string targetUrl,
    string username = "",
    string password = "")
    {
        var stepList = steps.ToList();
        var sb = new StringBuilder();

        sb.AppendLine("// ════════════════════════════════════════════════════════════");
        sb.AppendLine("// TestStudio Codegen — 自动生成 Playwright JS 执行脚本");
        sb.AppendLine($"// 生成时间: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"// 目标 URL : {targetUrl}");
        sb.AppendLine($"// 步骤数量 : {stepList.Count}");
        sb.AppendLine("// ════════════════════════════════════════════════════════════");
        sb.AppendLine();
        sb.AppendLine("const { chromium } = require('playwright');");
        sb.AppendLine();
        sb.AppendLine("(async () => {");
        sb.AppendLine("  const browser = await chromium.connectOverCDP('http://127.0.0.1:9222');");
        sb.AppendLine("  const context = browser.contexts()[0];");
        sb.AppendLine("  const page = context.pages()[0] || await context.newPage();");
        sb.AppendLine("  let frame = null;");
        sb.AppendLine();

        if (!string.IsNullOrEmpty(username) && !string.IsNullOrEmpty(password))
        {
            sb.AppendLine("  // ── 登录 ");
            sb.AppendLine($"  await page.goto('{JsEscape(targetUrl)}', {{ waitUntil: 'domcontentloaded', timeout: 30000 }});");
            sb.AppendLine("  try {");
            sb.AppendLine("    await page.waitForSelector(\"[placeholder='请输入登录名']\", { timeout: 5000 });");
            sb.AppendLine($"    await page.fill(\"[placeholder='请输入登录名']\", '{JsEscape(username)}');");
            sb.AppendLine($"    await page.fill(\"[placeholder='请输入密码']\", '{JsEscape(password)}');");
            sb.AppendLine("    await page.click(\"button:has-text('登录')\");");
            sb.AppendLine("    await page.waitForLoadState('networkidle', { timeout: 30000 });");
            sb.AppendLine("    console.log('✅ 登录成功');");
            sb.AppendLine("  } catch {");
            sb.AppendLine("    console.log('ℹ️ 已登录，跳过登录步骤');");
            sb.AppendLine("  }");
            sb.AppendLine();
        }

        sb.AppendLine($"  console.log('开始执行 {stepList.Count} 个录制步骤...');");
        sb.AppendLine();

        for (int i = 0; i < stepList.Count; i++)
        {
            var step = stepList[i];
            string label = string.IsNullOrEmpty(step.Comment) ? step.ToolName : step.Comment;

            sb.AppendLine($"  // ── 步骤 {i + 1}/{stepList.Count}: {JsEscape(label)}");
            sb.AppendLine($"  console.log('[{i + 1}/{stepList.Count}] {JsEscape(label)}');");
            sb.AppendLine("  try {");

            string body = GenerateSingleJsStepCode(step);
            foreach (var line in body.Split('\n'))
                sb.AppendLine("    " + line.TrimEnd('\r'));

            sb.AppendLine("  } catch (e) {");
            sb.AppendLine($"    console.log(`❌ 步骤 {i + 1} 失败: ${{e.message}}`);");
            sb.AppendLine("  }");
            sb.AppendLine();
        }

        sb.AppendLine("  console.log('✅ 所有步骤执行完成！');");
        sb.AppendLine("})();");

        return sb.ToString();
    }


    private string GenerateSingleJsStepCode(ToolCallStep step)
    {
        var a = step.Args ?? new Dictionary<string, string>();
        string G(string k, string def = "") => a.TryGetValue(k, out var v) ? v : def;

        switch (step.ToolName)
        {

            case "export_file":
                string jsText = JsEscape(G("text", "导出"));
                return "// ── 捕获下载流 ──\n"
                     + "const downloadPromise = page.waitForEvent('download');\n"
                     + $"await(frame || page).getByText('${jsText}').first().click();\n"
                     + "const download = await downloadPromise;\n"
                     + "const filePath = './downloads/' + download.suggestedFilename();\n"
                     + "await download.saveAs(filePath);\n"
                     + "console.log('✅ 文件已导出:', filePath);";

            case "navigate":
                return $"await page.goto('{JsEscape(G("url"))}', {{ waitUntil: 'domcontentloaded', timeout: 30000 }});\n"
                     + "await page.waitForLoadState('networkidle', { timeout: 20000 });";

            case "click_by_text":
                return $"await (frame || page).getByText('{JsEscape(G("text"))}').first().click();";

            case "click":
                return $"await (frame || page).locator('{JsEscape(G("selector"))}').click();";

            case "force_click":
                return $"await (frame || page).locator('{JsEscape(G("selector"))}').click({{ force: true }});";

            case "js_click":
                return $"await page.evaluate(() => document.querySelector('{JsEscape(G("selector"))}')?.click());";

            case "type":
            case "fill":
                return $"await (frame || page).locator('{JsEscape(G("selector", ".el-input__inner"))}').fill('{JsEscape(G("text"))}');";

            case "switch_to_iframe":
                if (!string.IsNullOrEmpty(G("selector")))
                    return $"frame = page.frameLocator('{JsEscape(G("selector"))}');\n"
                         + "console.log('→ 已切换到 iframe');";

                return $"frame = page.frameLocator('iframe').nth({G("index", "0")});\n"
                     + $"console.log('→ 已切换到 iframe[{G("index", "0")}]');";

            case "switch_to_main_frame":
                return "frame = null;\n"
                     + "console.log('← 已切换回主页面');";

            case "wait_for_modal":
                string title = G("title", "");
                string modalSelector = string.IsNullOrEmpty(title)
                    ? ".el-dialog"
                    : $".el-dialog:has-text('{JsEscape(title)}')";
                return $"await page.waitForSelector('{modalSelector}', {{ state: 'visible', timeout: 30000 }});";

            case "wait_for_load_state":
                return $"await page.waitForLoadState('{JsEscape(G("state", "networkidle"))}', {{ timeout: 30000 }});";

            case "wait_for_selector":
                return $"await page.waitForSelector('{JsEscape(G("selector"))}', "
                     + $"{{ state: '{JsEscape(G("state", "visible"))}', timeout: 30000 }});";

            case "wait_for_timeout":
                return $"await page.waitForTimeout({G("ms", G("timeout", "1000"))});";

            case "screenshot":
                return $"await page.screenshot({{ path: '{JsEscape(G("path", $"screenshot_{DateTime.Now:HHmmss}.png"))}', fullPage: true }});";

            case "assert":
                string selector = JsEscape(G("selector", "body"));
                string expected = JsEscape(G("expected", ""));
                string type = G("type", "contains");

                if (type == "equals")
                {
                    return $"const text = await page.locator('{selector}').innerText();\n"
                         + $"if (text.trim() !== '{expected}') throw new Error(`断言失败: 期望 {expected}, 实际 ${{text}}`);";
                }

                return $"const text = await page.locator('{selector}').innerText();\n"
                     + $"if (!text.includes('{expected}')) throw new Error(`断言失败: 期望包含 {expected}, 实际 ${{text}}`);";

            case "get_text":
                return $"const txt = await page.locator('{JsEscape(G("selector"))}').innerText();\n"
                     + "console.log(`获取文本: ${txt}`);";

            case "select_option":
                return $"await page.locator('{JsEscape(G("selector"))}').selectOption('{JsEscape(G("value", G("label", "")))}');";

            case "hover":
                return $"await page.locator('{JsEscape(G("selector"))}').hover();";

            case "scroll_into_view":
                return $"await page.locator('{JsEscape(G("selector"))}').scrollIntoViewIfNeeded();";

            case "evaluate":
                return $"await page.evaluate(`{JsEscape(G("expression"))}`);";

            default:
                return $"// ⚠️ 未知工具: {step.ToolName}\n"
                     + $"// 参数: {JsonConvert.SerializeObject(step.Args)}";
        }
    }

    private static string JsEscape(string s) =>
        s.Replace("\\", "\\\\")
         .Replace("`", "\\`")
         .Replace("'", "\\'")
         .Replace("\n", "\\n")
         .Replace("\r", "");

    #endregion

}