namespace Core.Models;

public class VersionModel : BindableBase
{
    private string _versionNumber = "";
    public string VersionNumber
    {
        get => _versionNumber;
        set => SetProperty(ref _versionNumber, value);
    }

    public DateTime LastOpened { get; set; } = DateTime.MinValue; // 从未打开时为默认值

    public DateTime CreatedDate { get; set; } = DateTime.Now;


    private string _description = "";
    public string Description
    {
        get => _description;
        set => SetProperty(ref _description, value);
    }

    private bool _isFixed;
    public bool IsFixed
    {
        get => _isFixed;

        set
        {
            if (SetProperty(ref _isFixed, value))
            {
                RaisePropertyChanged(nameof(StatusIcon));
                RaisePropertyChanged(nameof(StatusColor));
            }
        }
    }

    /// <summary>定版时间。旧配置里已定版的版本没有该值，UI 显示「时间未记录」，不拿创建时间冒充。</summary>
    public DateTime? FixedDate { get; set; }

    // UI 显示属性
    public string StatusIcon => IsFixed ? "\uEA75" : "\uEA73";
    public string StatusColor => IsFixed ? "#fad026" : "#569CD6";


    public override bool Equals(object obj)
    {
        if (obj is VersionModel other)
            return this.VersionNumber == other.VersionNumber;
        return false;
    }

    public override int GetHashCode() => VersionNumber?.GetHashCode() ?? 0;

}

