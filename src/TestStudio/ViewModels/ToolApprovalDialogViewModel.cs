using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Core.Models;

namespace TestStudio.ViewModels;

/// <summary>
/// 工具审批弹窗的 ViewModel。
///
/// 视觉分层：头部（图标 + 标题 + 关闭）→ 主体（说明 / 工具名徽章 / 内容代码块 / 风险提示）
/// → 底部（拒绝 / 允许执行）。强调色按操作类型区分：
/// 本地命令 = 橙（需要更谨慎地看），普通工具调用 = 紫。
/// </summary>
public class ToolApprovalDialogViewModel : BindableBase, IDialogAware
{
    public string Title => "工具审批";

    private ToolApprovalPrompt _prompt = new();
    public ToolApprovalPrompt Prompt
    {
        get => _prompt;
        private set => SetProperty(ref _prompt, value);
    }

    public string ToolName => string.IsNullOrWhiteSpace(_prompt.ToolName) ? "未知工具" : _prompt.ToolName;
    public string Headline => string.IsNullOrWhiteSpace(_prompt.Headline) ? "Agent 申请调用工具" : _prompt.Headline;
    public string Content => string.IsNullOrWhiteSpace(_prompt.Content) ? "(无内容)" : _prompt.Content;
    public string Language => string.IsNullOrWhiteSpace(_prompt.Language) ? "text" : _prompt.Language;
    public string Warning => _prompt.Warning;
    public bool HasWarning => !string.IsNullOrWhiteSpace(_prompt.Warning);

    /// <summary>头部图标：本地命令用闪电，普通工具用齿轮（Unicode，不依赖 codicon 码点）。</summary>
    public string IconGlyph => _prompt.IsCommand ? "\u26A1" : "\u2699";

    /// <summary>强调色（图标底、工具名徽章文字、允许按钮边框）。</summary>
    public Brush AccentBrush => _prompt.IsCommand
        ? Resolve("AccentOrangeBrush", "#F0883E")
        : Resolve("AccentPurpleBrush", "#A78BFA");

    /// <summary>强调色的低透明度底色（图标方块 / 徽章背景）。</summary>
    public Brush AccentSoftBrush => _prompt.IsCommand
        ? new SolidColorBrush(Color.FromArgb(0x26, 0xF0, 0x88, 0x3E))
        : new SolidColorBrush(Color.FromArgb(0x26, 0xA7, 0x8B, 0xFA));

    /// <summary>风险提示色。</summary>
    public Brush WarningBrush => Resolve("AccentYellowBrush", "#E3B341");

    public DelegateCommand AllowCommand { get; }
    public DelegateCommand DenyCommand { get; }
    public DelegateCommand CopyCommand { get; }

    // ── ★ 2026-11-19：到点自动关闭（有界审批）───────────────────────────
    //    为什么必须是**弹窗自己**关：调用侧走的是 Dispatcher.BeginInvoke + 模态 ShowDialog，
    //    外面套 Task.WhenAny 永远跑不到（线程被模态消息循环占着）。
    //    只有窗口知道怎么关自己，所以倒计时放在这里。
    private DispatcherTimer? _countdownTimer;
    private int _remainingSeconds;

    private string _autoCloseHint = "";
    /// <summary>倒计时提示（为空 = 不显示）。超时必须**可见**，不能悄悄发生。</summary>
    public string AutoCloseHint
    {
        get => _autoCloseHint;
        private set
        {
            if (SetProperty(ref _autoCloseHint, value))
                RaisePropertyChanged(nameof(HasAutoCloseHint));
        }
    }

    public bool HasAutoCloseHint => !string.IsNullOrEmpty(_autoCloseHint);

    public DialogCloseListener RequestClose { get; }

    public ToolApprovalDialogViewModel()
    {
        AllowCommand = new DelegateCommand(() =>
        {
            StopCountdown();      // 人已经作答，别让计时器到点再关一次
            RequestClose.Invoke(new DialogResult(ButtonResult.Yes));
        });

        DenyCommand = new DelegateCommand(() =>
        {
            StopCountdown();
            RequestClose.Invoke(new DialogResult(ButtonResult.No));
        });

        // 提供「复制」而不是让用户手抄命令 —— 关掉弹窗后还能拿去自查
        CopyCommand = new DelegateCommand(() =>
        {
            try { Clipboard.SetText(Content); } catch { /* 剪贴板被占用等，忽略 */ }
        });
    }

    public void OnDialogOpened(IDialogParameters parameters)
    {
        var p = parameters.GetValue<ToolApprovalPrompt>("prompt");
        if (p != null)
        {
            _prompt = p;
            // 一次性通知全部派生属性（ToolName/Headline/Content/AccentBrush/...）
            RaisePropertyChanged(string.Empty);
        }

        int timeoutSec = 0;
        if (parameters.ContainsKey("TimeoutSec"))
            timeoutSec = parameters.GetValue<int>("TimeoutSec");
        if (timeoutSec > 0) StartCountdown(timeoutSec);
    }

    private void StartCountdown(int seconds)
    {
        _remainingSeconds = seconds;
        UpdateHint();

        _countdownTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _countdownTimer.Tick += (_, _) =>
        {
            _remainingSeconds--;

            if (_remainingSeconds > 0)
            {
                UpdateHint();
                return;
            }

            StopCountdown();

            // timedOut=true 让服务侧能把"没人处理"与"用户点了拒绝"分开 ——
            // 两者都是不放行，但给模型的措辞不同（前者要说"别重试，找人"）。
            var parameters = new DialogParameters { { "timedOut", true } };
            RequestClose.Invoke(parameters, ButtonResult.Cancel);
        };

        _countdownTimer.Start();
    }

    private void UpdateHint()
        => AutoCloseHint = $"{_remainingSeconds}s 后自动按「拒绝」继续（无人处理时绝不放行）";

    private void StopCountdown()
    {
        if (_countdownTimer is null) return;
        _countdownTimer.Stop();
        _countdownTimer = null;
    }

    public bool CanCloseDialog() => true;

    public void OnDialogClosed()
    {
        // 不停表的话，窗口关了计时器还在跑，到点会去 Invoke 一个已关闭的窗口
        StopCountdown();
        AutoCloseHint = string.Empty;
    }

    private static Brush Resolve(string resourceKey, string fallbackHex)
    {
        if (Application.Current?.TryFindResource(resourceKey) is Brush b) return b;
        return (Brush)new BrushConverter().ConvertFromString(fallbackHex)!;
    }
}
