using System.Collections.ObjectModel;

namespace Core.Models;

public class ScenarioTabModel : BindableBase
{
    public string Id { get; set; } = Guid.NewGuid().ToString();

    // ✅ 统一暴露 Steps 属性（始终非 null：右侧执行面板直接绑定，避免空集合绑定失效）
    private ObservableCollection<ScenarioStepModel> _steps = new();
    public ObservableCollection<ScenarioStepModel> Steps
    {
        get => _steps;
        set => SetProperty(ref _steps, value ?? new ObservableCollection<ScenarioStepModel>());
    }

    // 当设置 UnderlyingModel 时，如果是场景，则同步 Steps
    private object _underlyingModel;
    public object UnderlyingModel
    {
        get => _underlyingModel;
        set
        {
            if (SetProperty(ref _underlyingModel, value))
            {
                if (value is ScenarioModel sm)
                {
                    Steps = sm.Steps;
                }
                else
                {
                    Steps = new ObservableCollection<ScenarioStepModel>(); // 脚本/文档没有步骤，但绑定仍需可用
                }
            }
        }
    }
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

    public string Icon { get; set; } = "\uEc20";
    public string IconColor { get; set; } = "#818CF8";

    // 快捷判断：Gherkin（含 JSON 持久化的场景模型）进入预览即可运行
    public bool CanRun => IsPreviewMode && (Language == "FEATURE" || UnderlyingModel is ScenarioModel);
    public string Language => Path.GetExtension(FilePath)?.TrimStart('.').ToUpper() ?? "TEXT";

    private bool _isPreviewMode;
    public bool IsPreviewMode
    {
        get => _isPreviewMode;

        set => SetProperty(ref _isPreviewMode, value);
    }

    // 记录打开时的内容，用于精确判断 IsDirty
    public string OriginalContent { get; set; }
}

