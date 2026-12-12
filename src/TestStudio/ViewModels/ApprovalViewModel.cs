
using Core.Models;
using System.Windows.Threading;


namespace TestStudio.ViewModels;

internal class ApprovalViewModel : BindableBase, IDialogAware
{
    public string Title => "AI 生成内容审核";

    private TestPackage _package;
    public TestPackage Package
    {
        get => _package;
        set => SetProperty(ref _package, value);
    }

    private string _userFeedback;
    public string UserFeedback
    {
        get => _userFeedback;
        set => SetProperty(ref _userFeedback, value);
    }


    /// <summary>
    /// 标题栏那句倒计时（如「无人值守：42s 后按当前稿放行」）。
    /// <para>自动放行最坏的形态是"悄悄替他点了通过"——用户回来只看到一份没有审核痕迹的方案。
    /// 所以倒计时必须可见：它回答了"我现在不点会发生什么"。</para>
    /// </summary>
    private string _autoPassHint = string.Empty;
    public string AutoPassHint
    {
        get => _autoPassHint;
        set => SetProperty(ref _autoPassHint, value);
    }

    private DispatcherTimer? _countdownTimer;
    private int _remainingSeconds;

    public DelegateCommand CancelCommand { get; }
    public DelegateCommand ApproveCommand { get; }
    public DelegateCommand RejectCommand { get; }
    public ApprovalViewModel(TestPackage package)
    {
        ApproveCommand = new DelegateCommand(OnApprove);
        RejectCommand = new DelegateCommand(OnReject);
        CancelCommand = new DelegateCommand(OnCancel);
    }

    private void OnApprove()
    {
        // 传递 Approved = true 的结果
        var parameters = new DialogParameters
        {
            { "Decision", new HumanDecision { Approved = true, ApprovalSource = "human", Feedback = "通过" } },
        };
        RequestClose.Invoke(parameters, ButtonResult.OK);
    }

    private void OnReject()
    {
        // 传递反馈意见
        var decision = new HumanDecision
        {
            Approved = false,
            Feedback = string.IsNullOrWhiteSpace(UserFeedback) ? "需要优化" : UserFeedback
        };
        var parameters = new DialogParameters { { "Decision", decision } };
        RequestClose.Invoke(parameters, ButtonResult.Cancel);
    }


    // 2. 关闭请求事件（这是关键，由 Prism 自动挂载）
    public DialogCloseListener RequestClose { get; }
    // 3. 是否允许关闭
    public bool CanCloseDialog() => true;

    // 4. 弹窗打开时的逻辑
    public void OnDialogOpened(IDialogParameters parameters)
    {
        // 从 Service 传过来的参数中获取数据包
        Package = parameters.GetValue<TestPackage>("Package");

        // ★ 2026-11-18（无人值守）：超时秒数由 PlanApprovalPolicy 算好传进来。
        //   弹窗自己负责"到点关闭"——只有窗口自己知道怎么关（RequestClose），
        //   服务侧只能放弃等待，放弃后窗口还留在屏幕上会挡住整个产品。
        int timeoutSec = 0;
        try
        {
            if (parameters.ContainsKey("TimeoutSec"))
                timeoutSec = parameters.GetValue<int>("TimeoutSec");
        }
        catch { /* 参数缺失按"不超时"处理（人工审核场景） */ }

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

            // 与 PlanApprovalPolicy 同一口径：放行 + 标来源。
            // 不这么做就会出现"服务侧已按超时放行，窗口还在等人点"的分裂状态。
            var decision = new HumanDecision
            {
                Approved = true,
                ApprovalSource = "timeout",
                Feedback = "无人值守：等待人工审核超时，按当前稿放行",
            };

            RequestClose.Invoke(new DialogParameters { { "Decision", decision } }, ButtonResult.OK);
        };

        _countdownTimer.Start();
    }

    private void UpdateHint()
        => AutoPassHint = $"无人值守：{_remainingSeconds}s 后按当前稿放行（将标注「未人工审核」）";

    private void StopCountdown()
    {
        if (_countdownTimer is null) return;
        _countdownTimer.Stop();
        _countdownTimer = null;
    }

    // 5. 弹窗关闭后的逻辑
    public void OnDialogClosed()
    {
        // 必须停表：不停的话窗口关了计时器还在跑，到点会去 Invoke 一个已关闭的窗口
        StopCountdown();
        AutoPassHint = string.Empty;
    }

    private void OnCancel()
    {
        OnReject();
    }

}
