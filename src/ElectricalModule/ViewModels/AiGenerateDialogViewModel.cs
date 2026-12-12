using Core.Models;

namespace ElectricalModule.ViewModels;

public class AiGenerateDialogViewModel : BindableBase, IDialogAware
{
    private string _promptText = "";
    public string PromptText
    {
        get => _promptText;
        set => SetProperty(ref _promptText, value);
    }

    private string _availableComponentsHint = "💡 提示：可以在要求中直接指名使用具体的元器件名称或位号。";
    public string AvailableComponentsHint
    {
        get => _availableComponentsHint;
        set => SetProperty(ref _availableComponentsHint, value);
    }

    public DelegateCommand ConfirmCommand { get; }
    public DelegateCommand CancelCommand { get; }
    public DelegateCommand<string> SelectPresetCommand { get; }

    public AiGenerateDialogViewModel()
    {
        ConfirmCommand = new DelegateCommand(OnConfirm);
        CancelCommand = new DelegateCommand(OnCancel);

        SelectPresetCommand = new DelegateCommand<string>(preset =>
        {
            if (!string.IsNullOrEmpty(preset)) PromptText = preset;
        });
    }

    private void OnConfirm()
    {
        if (string.IsNullOrWhiteSpace(PromptText)) return;

        var parameters = new DialogParameters { { "UserPrompt", PromptText.Trim() } };
        RequestClose.Invoke(parameters, ButtonResult.OK);
    }

    private void OnCancel()
    {
        RequestClose.Invoke(ButtonResult.Cancel);
    }

    // IDialogAware 接口实现
    public string Title => "AI 自动生成电气原理图";
    public DialogCloseListener RequestClose { get; }
    public bool CanCloseDialog() => true;

    public void OnDialogOpened(IDialogParameters parameters)
    {
        // 接收主界面传进来的自定义元件列表，为用户提供智能提示
        if (parameters.ContainsKey("CustomComponents"))
        {
            var customs = parameters.GetValue<List<ComponentTemplate>>("CustomComponents");
            if (customs != null && customs.Count > 0)
            {
                var names = string.Join("、", customs.Select(c => $"「{c.Name}」"));
                AvailableComponentsHint = $"📦 当前可调用的自定义元件: {names}。你可以在下方提示词中直接要求 AI 使用它们！";
            }
        }

        // 默认初始需求
        if (string.IsNullOrWhiteSpace(PromptText))
        {
            PromptText = "请帮我设计一个标准的电机启保停电路，包含 QF1 断路器、KM1 接触器和 FR1 热过载保护。";
        }
    }

    public void OnDialogClosed() { }
}