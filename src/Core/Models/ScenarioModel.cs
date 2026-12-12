using Core.Enums;
using System.Collections.ObjectModel;

namespace Core.Models;

public class ScenarioMode
{
    public string Name { get; set; }
    public string Mode { get; set; }
}

/// 场景中的具体步骤模型
public class ScenarioStepModel : BindableBase
{
    public string Keyword { get; set; } // Given, When, Then, And
    public string Text { get; set; }    // 步骤描述内容

    public int LineNumber { get; set; }

    private StepStatus _status = StepStatus.Pending;
    public StepStatus Status { get => _status; set => SetProperty(ref _status, value); }

    private string _log;
    public string Log { get => _log; set => SetProperty(ref _log, value); }
}


/// 业务场景模型：兼容 .feature 纯文本和 .json 持久化格式
public class ScenarioModel : TestBase
{
    // Id / Name / Description / Content / FilePath / Origin / CreateBy /
    // ImportOrCreatedDate / LastModifiedDate 均来自 TestBase。
    public ScenarioModel() : base(generateId: true) { }

    private string _featureName = "";
    /// <summary>Gherkin 的 Feature 名（解析结果）；未解析时回退到模型 Name。</summary>
    public string FeatureName
    {
        get => string.IsNullOrWhiteSpace(_featureName) ? Name : _featureName;
        set => SetProperty(ref _featureName, value);
    }

    public TestType Type { get; set; } = TestType.Functional;

    public DocStatus Status { get; set; } = DocStatus.Draft;

    // 供执行引擎使用的步骤集合（不一定需要序列化，可以动态解析）
    private ObservableCollection<ScenarioStepModel> _steps = new();
    public ObservableCollection<ScenarioStepModel> Steps { get => _steps; set => SetProperty(ref _steps, value); }

    private bool _isDirty;
    public bool IsDirty { get => _isDirty; set => SetProperty(ref _isDirty, value); }

    private bool _isPreviewMode = false; 
    public bool IsPreviewMode { get => _isPreviewMode; set => SetProperty(ref _isPreviewMode, value); }

    public string OriginalContent { get; set; } // 用于比对 IsDirty3
}
