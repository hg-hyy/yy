namespace Core.Models;

public class KeyValueModel : BindableBase
{
    private bool _isPlaceholder = false;
    public bool IsPlaceholder
    {
        get => _isPlaceholder;
        set => SetProperty(ref _isPlaceholder, value);
    }

    public string InternalId { get; } = Guid.NewGuid().ToString();

    private bool _isEnabled = true; // 默认勾选
    private string _key = "";
    private string _value = "";
    private string _description = "";

    public bool IsEnabled
    {
        get => _isEnabled;
        set => SetProperty(ref _isEnabled, value);
    }

    public string Key
    {
        get => _key;
        set
        {
            if (SetProperty(ref _key, value))
            {
                // 只要 Key 有值且当前是占位行，就转正
                if (IsPlaceholder && !string.IsNullOrWhiteSpace(value))
                {
                    IsPlaceholder = false;
                    IsEnabled = true;
                    // 手动触发通知，让 Behavior 能监听到状态转换
                    RaisePropertyChanged(nameof(IsPlaceholder));
                    RaisePropertyChanged(nameof(IsEnabled));
                }
            }
        }
    }

    public string Value
    {
        get => _value;
        set => SetProperty(ref _value, value);
    }

    public string Description
    {
        get => _description;
        set => SetProperty(ref _description, value);
    }

    private bool _hasError;
    public bool HasError
    {
        get => _hasError;
        set => SetProperty(ref _hasError, value);
    }

    private string _errorTip;
    public string ErrorTip
    {
        get => _errorTip;
        set => SetProperty(ref _errorTip, value);
    }

    // 辅助判断是否为空
    public bool IsEmpty => string.IsNullOrWhiteSpace(Key) && string.IsNullOrWhiteSpace(Value);
}