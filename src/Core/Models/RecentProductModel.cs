namespace Core.Models;

public class RecentProductModel : BindableBase
{
    private string _name;
    public string Name
    {
        get => _name;
        set => SetProperty(ref _name, value);
    }

    private string _path;
    public string Path
    {
        get => _path;
        set => SetProperty(ref _path, value);
    }

    public DateTime LastOpened { get; set; }
    public DateTime CreateDate { get; set; }


    private string _description;
    public string Description
    {
        get => _description;
        set => SetProperty(ref _description, value);
    }

    private bool _isActive;
    public bool IsActive
    {
        get => _isActive;
        set => SetProperty(ref _isActive, value);
    }

    private string _workspaceName;
    public string WorkspaceName
    {
        get => _workspaceName;
        set => SetProperty(ref _workspaceName, value);
    }

    // 分组显示的标题
    private string _groupHeader;
    public string GroupHeader
    {
        get => _groupHeader;
        set => SetProperty(ref _groupHeader, value);
    }

    private string _version;
    public string Version
    {
        get => _version;
        set => SetProperty(ref _version, value);
    }

    /// <summary>显示用的相对时间，如"今天"、"3天前"</summary>
    public string LastOpenedText => GetRelativeTime(LastOpened);

    /// <summary>路径缩略显示</summary>
    public string ShortPath => Path?.Length > 36
        ? "..." + Path.Substring(Path.Length - 33)
        : Path;

    /// <summary>项目名首字母，用于头像占位</summary>
    public string Initial => string.IsNullOrEmpty(Name) ? "?" : Name[0].ToString().ToUpper();

    private static string GetRelativeTime(DateTime dt)
    {
        var diff = DateTime.Now - dt;
        if (diff.TotalDays < 1) return "今天";
        if (diff.TotalDays < 2) return "昨天";
        if (diff.TotalDays < 7) return $"{(int)diff.TotalDays} 天前";
        if (diff.TotalDays < 30) return $"{(int)(diff.TotalDays / 7)} 周前";
        if (diff.TotalDays < 365) return $"{(int)(diff.TotalDays / 30)} 个月前";
        return $"{(int)(diff.TotalDays / 365)} 年前";
    }
}
