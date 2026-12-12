using Core.Enums;
using Core.Events;
using Core.Interfaces;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Newtonsoft.Json;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Tools.Services;

namespace LogModule.ViewModels;

public class TerminalViewModel : BindableBase, IDisposable
{
    private ConPtyTerminal _pty;

    private WebView2 _webView;

    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _pendingLogs = new();

    private bool _webViewReady = false;

    private TaskCompletionSource<string>? _commandTcs;

    private StringBuilder _commandOutputBuffer = new();

    private const string DoneMarker = "---TERMINAL_CMD_DONE---";

    /// <summary>给模型的一次命令执行上限（秒）。太短会把正常的长命令判成超时，太长会让一轮对话卡住。</summary>
    private const int TimeoutSeconds = 60;


    private IStorageService _storageService;

    private IStudioInterface _appContext;

    private IEventAggregator _ea;

    /// <summary>当前 Git 仓库根目录（由 GitModule 广播）；终端工作目录优先落在它上面。</summary>
    private string? _repositoryRoot;

    /// <summary>用户有未提交的输入行时不要注入 cd，避免打断正在敲的命令。</summary>
    private bool _userHasPendingInput;

    public TerminalViewModel(IStorageService StorageService, IEventAggregator ea,IStudioInterface studioInterface)
    {
        _storageService = StorageService;
        _appContext = studioInterface;
        _ea = ea;

        // ✅ 关键：将当前 ViewModel 的执行方法注入到 AI 工具类中
        //BuiltinAgentTools.TerminalRunner = this.RunCommandForAgentAsync;

        _ea.GetEvent<RunTerminalCommandEvent>().Subscribe(ExecuteCommand);
        // ★ 2026-11-17：SSH.NET 直连执行时把"命令 + 结果"镜像到这里（只追加，不执行）。
        //   用户仍能在终端面板看到每条远程命令，而模型拿到的是结构化结果。
        _ea.GetEvent<AppendTerminalTextEvent>().Subscribe(WriteLog);
        _ea.GetEvent<NucleiLogEvent>().Subscribe(WriteLog);
        _ea.GetEvent<GitRepositoryPathChangedEvent>().Subscribe(OnRepositoryPathChanged);


        // ✅ 核心修改：在构造函数里就实例化 PTY
        _pty = new ConPtyTerminal();
        _pty.OutputReceived += OnPtyOutputReceived;

        // ✅ 立即启动 PTY 进程，不再等待 UI 初始化
        StartPtyQuietly();
    }

    private string GetAvailableShell()
    {
        // 优先级：pwsh (PowerShell Core) -> powershell (Windows PowerShell) -> cmd (Command Prompt)
        string[] shells = { "pwsh.exe", "powershell.exe", "cmd.exe" };

        foreach (var shell in shells)
        {
            if (ExistsInPath(shell))
            {
                return shell;
            }
        }

        return "cmd.exe"; // 最后的保底方案
    }

    private bool ExistsInPath(string fileName)
    {
        // 检查环境变量 PATH 中是否存在该执行文件
        var values = Environment.GetEnvironmentVariable("PATH");
        if (values == null) return false;

        foreach (var path in values.Split(Path.PathSeparator))
        {
            var fullPath = Path.Combine(path, fileName);
            if (File.Exists(fullPath))
            {
                return true;
            }
        }
        return false;
    }

    private void StartPtyQuietly()
    {
        var p = _appContext.CurrentProductModel;
        var v = p?.ActiveVersionModel?.VersionNumber;

        // 产品还没打开时也可能有仓库：仍按仓库根目录启动，保证能直接执行 git 命令
        var productFolder = p == null
            ? null
            : _storageService.GetFolder(p.ProductName, v, FolderCategory.TestScripts);

        var dir = TerminalWorkingDirectory.Resolve(_repositoryRoot, productFolder,
            AppDomain.CurrentDomain.BaseDirectory);

        // ✅ 动态检测可用的 Shell
        string shell = GetAvailableShell();

        // PowerShell 系列加 -NoLogo：不打印启动横幅（横幅按控制台宽度排版，窄窗口易出问题）
        var commandLine = shell.EndsWith("cmd.exe", StringComparison.OrdinalIgnoreCase)
            ? shell
            : shell + " -NoLogo";

        try
        {
            // 启动后台进程（尺寸下限由 ConPtyTerminal 内部夹紧）
            _pty.Start(cols: 120, rows: 30, shell: commandLine, workDir: dir);
        }
        catch (Exception ex)
        {
            // ConPTY 不可用（Windows 版本过低）或进程启动失败：给出可读提示，不影响日志面板其它功能
            WriteLog($"[终端] 无法启动 {shell}：{ex.Message}\r\n");
        }
    }

    public void Initialize(WebView2 webView)
    {
        // 视图来回切换会重复调用：只允许挂一次消息监听，否则一次按键会被写进终端多遍
        if (_webView != null) return;

        _webView = webView;
        _webView.CoreWebView2.WebMessageReceived += OnWebMessageReceived;

        _webViewReady = true;

        // ✅ flush 在 WebView 就绪前积压的日志
        while (_pendingLogs.TryDequeue(out var pending))
            WriteLog(pending);

        // UI 准备好了，发送一次当前尺寸
        SendActualSize();
    }

    /// <summary>
    /// 仓库根目录变化：把终端切到新仓库，方便直接执行 git 命令。
    /// 用户正在输入时不注入（避免打断/污染命令行），只记住新路径。
    /// </summary>
    private void OnRepositoryPathChanged(string? path)
    {
        _repositoryRoot = path;

        if (string.IsNullOrWhiteSpace(path)) return;
        if (_userHasPendingInput) return;
        if (_pty == null) return;

        try
        {
            _pty.Write($"cd \"{path}\"\r");
        }
        catch (Exception)
        {
            // 终端已退出等时序问题：忽略，下次启动会用新目录
        }
    }

    private void OnPtyOutputReceived(string text)
    {
        Application.Current.Dispatcher.BeginInvoke(new Action(() =>
        {
            // 1. 发送给 UI (如果 UI 已初始化)
            var webViewReady = _webView?.CoreWebView2;
            if (webViewReady != null)
            {
                var msg = new { type = "OUTPUT", value = text };
                _webView.CoreWebView2.PostWebMessageAsJson(JsonConvert.SerializeObject(msg));
            }

            // 2. 捕获给 Agent
            if (_commandTcs != null)
            {
                _commandOutputBuffer.Append(text);
                if (text.Contains(DoneMarker))
                {
                    var result = _commandOutputBuffer.ToString().Replace(DoneMarker, "").Trim();
                    var tcs = _commandTcs;
                    _commandTcs = null;
                    tcs.SetResult(result);
                }
            }
        }));
    }

    /// <summary>旧签名：沿用默认超时（60s）。</summary>
    public Task<string> RunCommandForAgentAsync(string command) => RunCommandForAgentAsync(command, TimeoutSeconds);

    /// <summary>
    /// 供 Agent 调用的异步执行方法。
    /// ★ 2026-11-17：超时改成可按命令调整（默认 60s，上限 3600s）——
    ///   `apt install` / 编译这类命令 60 秒必超时，而超时后命令其实还在远端跑。
    /// </summary>
    public async Task<string> RunCommandForAgentAsync(string command, int timeoutSeconds)
    {
        int timeoutLimit = Math.Clamp(timeoutSeconds, 5, 3600);
        if (_pty == null) return "错误：终端未初始化。";
        if (_commandTcs != null) return "错误：终端正忙。";

        // 1. 创建实例

        // ✅ 关键修复：定义一个局部变量 tcs 来捕获这个实例
        var tcs = new TaskCompletionSource<string>();
        _commandTcs = tcs; // 赋值给全局变量供回调函数使用
        _commandOutputBuffer.Clear();

        try
        {
            //string wrappedCommand = $"\r\n{command}\r\n echo '{DoneMarker}'\r\n";

            string shell = GetAvailableShell();
            string wrappedCommand;

            if (shell == "cmd.exe")
            {
                // CMD 语法：使用 & 连接命令，且 echo 不需要引号（引号会被打印出来）
                wrappedCommand = $"\r\n{command}\r\n echo {DoneMarker}\r\n";
            }
            else
            {
                // PowerShell 语法
                wrappedCommand = $"\r\n{command}\r\n echo '{DoneMarker}'\r\n";
            }


            // 2. 写入命令
            _pty.Write(wrappedCommand);
            _ea.GetEvent<OpenLogPanelEvent>().Publish();
            _ea?.GetEvent<SwitchLogTabEvent>()?.Publish(2);

            // 3. ✅ 关键修复：等待【局部变量】tcs 的 Task
            // 即使回调函数把全局字段 _commandTcs 设为了 null，这里的局部 tcs 依然有效
            var timeout = Task.Delay(TimeSpan.FromSeconds(timeoutLimit));
            var completedTask = await Task.WhenAny(tcs.Task, timeout);

            if (completedTask == timeout)
            {
                // 如果超时，手动清理全局状态
                if (_commandTcs == tcs) _commandTcs = null;
                // ★ 2026-11-15：超时要说清"可能还在跑 / 可能在等输入"，否则模型会当成失败重试
                return $"终端执行超时（{timeoutLimit} 秒内没看到结束标记）：命令可能仍在运行，"
                       + "也可能它在前台等待输入。先确认状态，不要直接重跑。";
            }

            var result = await tcs.Task;

            // ★ 2026-11-15：PTY 输出带 ANSI 控制序列，模型侧没有解释器，
            //   不洗掉就是一堆 \x1b[?25h 白占 token。洗完之后再去回显行/提示符。
            var cleaned = Shared.Services.TerminalOutputSanitizer.Clean(result);

            // ✅ 核心优化：从捕获的内容中移除“用户输入的命令本身”和“提示符”
            return FilterAgentResult(cleaned, command);
        }
        catch (Exception ex)
        {
            if (_commandTcs == tcs) _commandTcs = null;
            return $"执行异常: {ex.Message}";
        }
    }


    public void WriteLog(string text)
    {
        if (!_webViewReady || _webView?.CoreWebView2 == null)
        {
            // WebView 还没就绪，先缓存
            _pendingLogs.Enqueue(text);
            return;
        }

        var msg = new { type = "OUTPUT", value = text };
        Application.Current.Dispatcher.InvokeAsync(() =>
            _webView.CoreWebView2.PostWebMessageAsJson(JsonConvert.SerializeObject(msg)));
    }


    private string FilterAgentResult(string raw, string originalCommand)
    {
        var lines = raw.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.RemoveEmptyEntries)
                       .Select(l => l.Trim())
                       .ToList();

        var filteredLines = lines.Where(line =>
            !line.Contains(originalCommand) &&
            !line.Contains(DoneMarker) &&
            // 通用匹配提示符：匹配类似于 "C:\Users>" 或 "PS C:\>" 的行
            !Regex.IsMatch(line, @"^[A-Z]:\\.*>$") &&
            !Regex.IsMatch(line, @"^PS [A-Z]:\\.*>$")
        ).ToList();

        return string.Join("\n", filteredLines);
    }


    private string FilterAgentResult111(string raw, string originalCommand)
    {
        var lines = raw.Split('\n')
                       .Select(l => l.Trim())
                       .Where(l => !string.IsNullOrWhiteSpace(l))
                       .ToList();

        // 过滤掉包含命令本身的行、包含 DoneMarker 的行、以及 PowerShell 的提示符行 (PS C:\>...)
        var filteredLines = lines.Where(line =>
            !line.Contains(originalCommand) &&
            !line.Contains(DoneMarker) &&
            !Regex.IsMatch(line, @"^PS [A-Z]:\\.*>$")
        ).ToList();

        return string.Join("\n", filteredLines);
    }

    private void OnWebMessageReceived(object sender,

        CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var type = doc.RootElement.GetProperty("type").GetString();

            switch (type)
            {
                case "INPUT":
                    var input = doc.RootElement.GetProperty("value").GetString();
                    // 回车后视为一行结束；其余按键视为"正在输入"，此时不要注入 cd
                    if (!string.IsNullOrEmpty(input) && input.Contains('\r'))
                        _userHasPendingInput = false;
                    else if (!string.IsNullOrEmpty(input))
                        _userHasPendingInput = true;

                    _pty?.Write(input);
                    break;

                case "RESIZE":
                    var cols = (short)doc.RootElement.GetProperty("cols").GetInt32();
                    var rows = (short)doc.RootElement.GetProperty("rows").GetInt32();
                    // 面板隐藏/折叠时 xterm 可能算出 0：直接忽略，避免把子进程控制台改成非法尺寸
                    if (cols > 0 && rows > 0)
                        _pty?.Resize(cols, rows);
                    break;

                case "READY":
                    // ✅ 页面就绪后延迟一帧再发尺寸，确保 WPF 布局已完成
                    Application.Current.Dispatcher.BeginInvoke(
                        DispatcherPriority.Loaded, new Action(SendActualSize));
                    break;
            }
        }
        catch (Exception ex)
        {
            // JS 桥接是外部输入边界：消息格式异常不能直接把 UI 线程打崩
            Core.Services.Log.Error($"终端消息处理失败: {ex.Message}", "Terminal");
        }
    }

    public void SendActualSize()
    {
        if (_webView?.CoreWebView2 == null) return;

        var dpi = VisualTreeHelper.GetDpi(_webView);
        // 逻辑宽度 * DPI 缩放 = 物理像素宽度
        int pWidth = (int)Math.Floor(_webView.ActualWidth * dpi.DpiScaleX);
        int pHeight = (int)Math.Floor(_webView.ActualHeight * dpi.DpiScaleY);

        if (pWidth > 0)
        {
            var msg = new { type = "SIZE", width = pWidth, height = pHeight };
            _webView.CoreWebView2.PostWebMessageAsJson(JsonConvert.SerializeObject(msg));
        }
    }

    public void RequestFocus()
    {
        if (_webView?.CoreWebView2 == null) return;
        Application.Current.Dispatcher.BeginInvoke(
            DispatcherPriority.Loaded, new Action(SendActualSize));
    }

    private void ExecuteCommand(string command)
    {
        if (_pty != null)
        {
            // ✅ 核心：通过 PTY 写入命令并在末尾加 \r 触发执行
            _pty.Write(command + "\r");

            // 联动：切换到终端所在的 Tab (假设是索引 2)
            _ea.GetEvent<SwitchLogTabEvent>().Publish(2);
        }
    }
    public void Dispose()
    {
        _pty?.Dispose();
    }
}