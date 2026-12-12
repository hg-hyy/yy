using System.IO;

namespace Core.Models;

public class EditorTabModel : BindableBase
{
    public string Id { get; set; } = Guid.NewGuid().ToString();

    public object UnderlyingModel { get; set; } // 存储 TestPlan 或 TestReport 对象
    public int StepNumber { get; set; }
    public string FilePath { get; set; }

    private string _title;
    public string Title
    {
        get => _title;
        set => SetProperty(ref _title, value);
    }

    private string _content = "";
    public string Content
    {
        get => _content;
        set { SetProperty(ref _content, value); IsDirty = true; }
    }

    private bool _isActive;
    public bool IsActive
    {
        get => _isActive;
        set => SetProperty(ref _isActive, value);
    }

    private bool _isDirty;
    public bool IsDirty
    {
        get => _isDirty;
        set => SetProperty(ref _isDirty, value);
    }

    public string Icon { get; set; } = "\uEB1D";
    public string IconColor { get; set; } = "#818CF8";
    public string Language => Path.GetExtension(FilePath)?.TrimStart('.').ToUpper() ?? "TEXT";
    public string Encoding { get; set; } = "UTF-8";
}

