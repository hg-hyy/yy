using System.Text.RegularExpressions;
using FluentAssertions;
using SecurityModule.ViewModels;
using Xunit;

namespace StudioTest;

/// <summary>
/// 安全扫描页「底部实时日志」的判据（2026-11-20）。
///
/// <para><b>原来这个区域的三个错</b>（都不报错，只能靠断言钉住）：</para>
/// <list type="number">
/// <item>日志只接 SSH tail 的服务端日志，而「连上了 / 起了任务 / 进度 40%」只进全局日志
/// ⇒ 用户在页面上一行都看不到本次操作；</item>
/// <item>SSH 凭据硬编码 root/root，只有恰好口令也是 root 的机器能连上，其余静默失败；</item>
/// <item>连不上时页面上没有任何提示 —— 日志区永远空白，看起来像「没有日志」。</item>
/// </list>
///
/// <para>这里刻意用**静态契约**（剥掉注释后看代码）而不是构造 VM：VM 的四个依赖是真实服务，
/// 为测一行日志去 mock 四个接口成本远大于收益，而这类回退恰恰都是「代码被人改回去」。</para>
/// </summary>
public class GvmLogPanelTests
{
    private static string Read(params string[] parts)
        => File.ReadAllText(Path.Combine([TestRepo.Root(), .. parts]));

    /// <summary>
    /// 去掉注释（`//`、`/* */`、`<!-- -->`）。
    /// <para>注释里会引用旧写法做说明，不剥掉的话 `NotContain` 会把「解释」当成「还在用」。</para>
    /// </summary>
    private static string CodeOnly(string text)
    {
        text = Regex.Replace(text, @"<!--(?s).*?-->", "");
        text = Regex.Replace(text, @"/\*(?s).*?\*/", "");
        text = Regex.Replace(text, @"//[^\n]*", "");
        return text;
    }

    private static string VmCode() => CodeOnly(Read("src", "SecurityModule", "ViewModels", "GvmScanViewModel.cs"));
    private static string XamlCode() => CodeOnly(Read("src", "SecurityModule", "Views", "GvmScanView.xaml"));
    private static string CodeBehind() => CodeOnly(Read("src", "SecurityModule", "Views", "GvmScanView.xaml.cs"));

    // ── 纯函数：级别着色 ──────────────────────────────────────────────

    [Fact]
    public void ColorFor_MapsLevels()
    {
        GvmScanViewModel.ColorFor("error").Should().Be("#EF4444");
        GvmScanViewModel.ColorFor("warning").Should().Be("#F59E0B");
        GvmScanViewModel.ColorFor("success").Should().Be("#10B981");
        GvmScanViewModel.ColorFor("debug").Should().Be("#6B7280");
        GvmScanViewModel.ColorFor(null).Should().Be("#DCDCDC", "不认识的一律浅灰，不能整片红");
    }

    // ── 页面日志的行为契约 ────────────────────────────────────────────

    [Fact]
    public void AppendUiLog_HasSingleCap_AndRefreshesHeader()
    {
        var code = VmCode();

        code.Should().Contain("MaxLogLines = 500", "上限只该有一处（原来 1000 与 500 两处打架）");
        code.Should().Contain("while (LiveLogs.Count > MaxLogLines)",
            "超出时从最早的行开始丢；不能清空，用户还要看前因");
        code.Should().Contain("RaisePropertyChanged(nameof(LogHeaderText))",
            "折叠时看不到内容，标题里的行数必须动，否则像是没反应");
    }

    [Fact]
    public void AppendUiLog_DropsBlankLines_AndExpandsOnError()
    {
        var code = VmCode();

        code.Should().Contain("string.IsNullOrWhiteSpace(message)", "空行会把日志区刷成一片空白");
        code.Should().Contain("if (level == \"error\") IsLogExpanded = true", "折叠着报错等于没报");
    }

    [Fact]
    public void AppendUiLog_MarshalsToUiThread()
    {
        var code = VmCode();

        code.Should().Contain("dispatcher.CheckAccess()",
            "调用方来自轮询线程 / SSH 读取线程，直接改 ObservableCollection 会抛跨线程异常");
        code.Should().Contain("BeginInvoke");
    }

    // ── 服务端流：可选、失败可见、会停 ────────────────────────────────

    [Fact]
    public void SshStream_IsNotHardcodedToRootRoot()
    {
        var code = VmCode();

        code.Should().NotContain("\"root\"",
            "硬编码 root/root 只有恰好口令也是 root 的机器能连上，其余静默失败");

        code.Should().Contain("SshUser", "SSH 账号要从配置读");
        code.Should().Contain("SshLogPath", "日志路径各发行版不同，不能写死");
        code.Should().Contain("服务端日志流未启用", "没配 SSH 时要明说，而不是留一个空日志区");
    }

    [Fact]
    public void SshStream_FailureIsVisibleOnThePage()
    {
        VmCode().Should().Contain("服务端日志流不可用", "失败过去只进全局日志，页面上只剩空白");
    }

    [Fact]
    public void LogStream_IsStoppedOnDisconnectStopAndFinally()
    {
        var code = VmCode();
        code.Should().Contain("public void StopLiveLogs()");

        int calls = Regex.Matches(code, @"StopLiveLogs\(\);").Count;
        calls.Should().BeGreaterThanOrEqualTo(3,
            "断开连接、停止扫描、扫描收尾（finally）都要收流，否则 tail -f 会一直挂在服务端");
    }

    [Fact]
    public void KeyActionsAreWrittenToThePageLog()
    {
        var code = VmCode();

        code.Should().Contain("连接成功：", "连接成功要落到页面日志");
        code.Should().Contain("连接失败：", "连接失败要落到页面日志");
        code.Should().Contain("任务已就绪：", "起扫过程要可见");
        code.Should().Contain("进度 {task.Progress}%", "进度要可见");
        code.Should().Contain("扫描已取消", "取消要可见");
        code.Should().Contain("扫描异常：", "异常要可见");
    }

    [Fact]
    public void StreamLoop_UsesReadLineNull_NotEndOfStream()
    {
        // EndOfStream 在 SSH 网络流上会「探测式读取」，某些实现下一次就返回 true，
        // tail -f 只读到启动时那 50 行历史就退出 —— 看起来「日志不更新」
        var svc = CodeOnly(Read("src", "Tools", "Services", "GvmService.cs"));

        svc.Should().NotContain("!reader.EndOfStream");
        svc.Should().Contain("line is null");
    }

    // ── 视图层 ───────────────────────────────────────────────────────

    [Fact]
    public void View_BindsHeaderAndExpandedState()
    {
        var xaml = XamlCode();

        xaml.Should().Contain("LogHeaderText");
        xaml.Should().Contain("IsLogExpanded");
    }

    [Fact]
    public void View_DropsDeadVirtualization()
    {
        // ItemsControl 外层是 ScrollViewer，VirtualizingStackPanel 不生效（白写）
        XamlCode().Should().NotContain("VirtualizingStackPanel");
    }

    [Fact]
    public void CodeBehind_DoesNotCastDataContextInConstructor()
    {
        var code = CodeBehind();

        code.Should().NotContain("(GvmScanViewModel)this.DataContext",
            "构造函数里 DataContext 可能还是 null，强转会 NRE，整个安全页打不开");
        code.Should().Contain("DataContextChanged");
    }

    [Fact]
    public void CodeBehind_DoesNotForceScrollWhenUserIsReadingHistory()
    {
        // 无条件 ScrollToEnd 会在用户往上翻时把他拽回底部
        CodeBehind().Should().Contain("ScrollableHeight");
    }
}
