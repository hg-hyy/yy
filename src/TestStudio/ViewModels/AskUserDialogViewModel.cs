using Core.Models;
using System.Windows.Threading;

namespace TestStudio.ViewModels;

/// <summary>
/// 「AI 向用户提问」对话框的 ViewModel。
///
/// ★ 取消（不回答）与提交是**同等合法**的出路：取消时 answer=null，
///   工具层会把它翻译成「用户未回答，基于现有信息继续」——
///   防死循环的关键是**不许让模型觉得提问失败要重试**。
/// </summary>
public class AskUserDialogViewModel : BindableBase, IDialogAware
{
    public string Title => "AI 提问";

    private AgentAskUserPrompt _prompt = new();
    public AgentAskUserPrompt Prompt
    {
        get => _prompt;
        private set => SetProperty(ref _prompt, value);
    }

    public string Owner => $"来自：{_prompt.Owner}";
    public string Question => string.IsNullOrWhiteSpace(_prompt.Question) ? "(问题为空)" : _prompt.Question;

    private string _answerText = "";
    public string AnswerText
    {
        get => _answerText;
        set => SetProperty(ref _answerText, value);
    }

    public IReadOnlyList<string> ChoiceList => _prompt.Choices;
    public bool HasChoices => _prompt.Choices.Count > 0;

    /// <summary>
    /// 标题下那句倒计时（如「无人值守：38s 后自动按未回答继续」）。
    /// <para>超时最坏的形态是"悄悄替他放弃了提问"——用户回来只看到 agent 自己猜了个假设。
    /// 倒计时回答了"我现在不答会发生什么"。</para>
    /// </summary>
    private string _autoCloseHint = string.Empty;
    public string AutoCloseHint
    {
        get => _autoCloseHint;
        set => SetProperty(ref _autoCloseHint, value);
    }

    private DispatcherTimer? _countdownTimer;
    private int _remainingSeconds;

    public DialogCloseListener RequestClose { get; }

    public DelegateCommand<string> ChoiceCommand { get; }
    public DelegateCommand ConfirmCommand { get; }
    public DelegateCommand CancelCommand { get; }

    public AskUserDialogViewModel()
    {
        // 点选项 = 直接把选项填进回答框（用户还能改）
        ChoiceCommand = new DelegateCommand<string>(choice =>
        {
            if (!string.IsNullOrWhiteSpace(choice))
                AnswerText = choice;
        });

        ConfirmCommand = new DelegateCommand(() =>
        {
            var answer = (AnswerText ?? "").Trim();
            if (answer.Length == 0) return;   // 空回答视为未作答，等用户输入或取消

            // 写法与 ApprovalViewModel 一致：Invoke(parameters, result)
            RequestClose.Invoke(new DialogParameters { { "answer", answer } }, ButtonResult.OK);
        });

        CancelCommand = new DelegateCommand(() =>
        {
            // 显式空 answer = 用户明确不回答（工具层翻译成「基于现有信息继续」）
            RequestClose.Invoke(new DialogParameters { { "answer", "" } }, ButtonResult.Cancel);
        });
    }

    public void OnDialogOpened(IDialogParameters parameters)
    {
        var p = parameters.GetValue<AgentAskUserPrompt>("prompt");
        if (p != null) Prompt = p;
        RaisePropertyChanged(string.Empty);

        // ★ 2026-11-18（无人值守）：超时秒数由 AskUserPolicy 算好传进来。
        //   到点必须**由窗口自己关闭**（RequestClose），否则服务侧只能放弃等待，
        //   窗口还会留在屏幕上挡住整个产品——这在无人值守回来时非常刺眼。
        int timeoutSec = 0;
        try
        {
            if (parameters.ContainsKey("TimeoutSec"))
                timeoutSec = parameters.GetValue<int>("TimeoutSec");
        }
        catch { /* 参数缺失 = 不超时（旧调用方 / 人工场景） */ }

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

            // timedOut=true 是关键：让工具层能把"没人答"与"用户点了取消"分开说
            var parameters = new DialogParameters
            {
                { "answer", "" },
                { "timedOut", true },
            };

            RequestClose.Invoke(parameters, ButtonResult.Cancel);
        };

        _countdownTimer.Start();
    }

    private void UpdateHint()
        => AutoCloseHint = $"无人值守：{_remainingSeconds}s 后自动按「未回答」继续（agent 会自己拿主意并说明假设）";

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
}
