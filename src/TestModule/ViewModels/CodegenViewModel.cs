using Core.Events;
using Core.Interfaces;
using Core.Models;
using Newtonsoft.Json;
using Shared.Services;
using Core.Services;
using System.Collections.ObjectModel;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Windows;

namespace TestModule.ViewModels;

public class ToolCallStepViewModel : BindableBase
{
    public ToolCallStep Step { get; }
    public int Index { get; set; }

    // ── 可编辑字段 ──
    private string _toolName;
    public string ToolName
    {
        get => _toolName;
        set
        {
            if (SetProperty(ref _toolName, value))
            {
                Step.ToolName = value;
                RaisePropertyChanged(nameof(Display));
                RaisePropertyChanged(nameof(Color));
                RaisePropertyChanged(nameof(Icon));
            }
        }
    }

    private string _comment;
    public string Comment
    {
        get => _comment;
        set
        {
            if (SetProperty(ref _comment, value))
            {
                Step.Comment = value;
                RaisePropertyChanged(nameof(Display));
            }
        }
    }

    // 当你从后端加载数据，或者需要更新 ArgsJson 字符串显示时调用
    public void UpdateArgsJsonFromModel()
    {
        var options = new JsonSerializerOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            WriteIndented = true // 建议编辑模式下设为 true，方便用户阅读
        };
        // 将 Dictionary 序列化回字符串
        ArgsJson = JsonConvert.SerializeObject(Step.Args);
    }

    // Args 的可编辑展示（JSON 字符串）
    private string _argsJson;
    public string ArgsJson
    {
        get => _argsJson;
        set
        {
            if (SetProperty(ref _argsJson, value))
            {
                try
                {
                    var opts = new JsonSerializerOptions
                    {
                        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                        PropertyNameCaseInsensitive = true
                    };
                    var parsed = JsonConvert.DeserializeObject<Dictionary<string, string>>(value);

                    if (parsed != null)
                    {
                        Step.Args.Clear();
                        foreach (var kv in parsed)
                            Step.Args[kv.Key] = kv.Value;

                        RaisePropertyChanged(nameof(Display));
                    }
                }
                catch { /* JSON 不合法时保留旧值 */ }
            }
        }
    }

    private bool _isEditing;
    public bool IsEditing
    {
        get => _isEditing;
        set => SetProperty(ref _isEditing, value);
    }

    public string Display =>
        string.IsNullOrEmpty(Comment)
            ? $"{ToolName}({ArgsJson})"
            : $"{Comment}  [{ToolName} {ArgsJson}]";

    public string Color => ToolName switch
    {
        "switch_to_iframe" => "#F59E0B",
        "switch_to_main_frame" => "#F59E0B",
        "click_by_text" => "#3B82F6",
        "click" => "#3B82F6",
        "type" => "#22C55E",
        "wait_for_modal" => "#8B5CF6",
        "wait_for_load_state" => "#8B5CF6",
        "navigate" => "#06B6D4",
        "assert" => "#EC4899",
        "screenshot" => "#64748B",
        _ => "#94A3B8"
    };

    public string Icon => ToolName switch
    {
        "switch_to_iframe" => "⇥",
        "switch_to_main_frame" => "⇤",
        "click_by_text" => "👆",
        "click" => "🖱",
        "type" => "⌨",
        "wait_for_modal" => "⏳",
        "wait_for_load_state" => "⌛",
        "navigate" => "🌐",
        "assert" => "✓",
        "screenshot" => "📷",
        _ => "◆"
    };

    // 所有可选工具名（供 ComboBox）
    public static List<string> AllToolNames { get; } = new()
    {
        "switch_to_iframe", "switch_to_main_frame",
        "click_by_text", "click", "force_click", "js_click",
        "type", "hover", "select_option", "scroll_into_view",
        "wait_for_selector", "wait_for_modal", "wait_for_load_state",
        "get_text", "evaluate", "screenshot", "assert", "navigate"
    };

    public ToolCallStepViewModel(ToolCallStep step, int index)
    {

        Step = step;
        Index = index;
        _toolName = step.ToolName;
        _comment = step.Comment;

        var opts = new JsonSerializerOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            WriteIndented = false
        };
        _argsJson = JsonConvert.SerializeObject(step.Args);
    }
}

public class CodegenViewModel : BindableBase
{
    #region 属性

    private CancellationTokenSource? _cts;
    public ObservableCollection<ToolCallStepViewModel> ParsedSteps { get; } = new();
    // ── 模板选择 ──
    public ObservableCollection<TestCaseTemplate> AvailableTemplates { get; } = new();
    public ObservableCollection<TestPlan> AvailableTestPlans { get; } = new();
    public ObservableCollection<TestCase> ExistingCases { get; } = new();

    public List<string> Browsers { get; } = new() { "chromium", "firefox", "webkit", "chrome", "msedge" };

    private string _selectedBrowser = "msedge";
    public string SelectedBrowser
    {
        get => _selectedBrowser;
        set => SetProperty(ref _selectedBrowser, value);
    }


    private string _recordUrl = "";
    public string RecordUrl
    {
        get => _recordUrl;
        set => SetProperty(ref _recordUrl, value);
    }

    private string _testGoal = "";
    public string TestGoal
    {
        get => _testGoal;
        set => SetProperty(ref _testGoal, value);
    }

    // ── 输出 ──
    private string _rawCode = "";
    public string RawCode
    {
        get => _rawCode;
        set => SetProperty(ref _rawCode, value);
    }

    private string _status = "就绪";
    public string Status
    {
        get => _status;
        set => SetProperty(ref _status, value);
    }

    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        set { SetProperty(ref _isBusy, value); RaisePropertyChanged(nameof(CanRecord)); }
    }

    private bool _aiEnhance = true;
    public bool AiEnhance
    {
        get => _aiEnhance;
        set => SetProperty(ref _aiEnhance, value);
    }
    // 提示词编辑属性
    private string _systemArchText;
    public string SystemArchText
    {
        get => _systemArchText;
        set => SetProperty(ref _systemArchText, value);
    }

    private string _enhancePromptText;
    public string EnhancePromptText
    {
        get => _enhancePromptText;
        set => SetProperty(ref _enhancePromptText, value);
    }

    private string _postRulesText;
    public string PostRulesText
    {
        get => _postRulesText;
        set => SetProperty(ref _postRulesText, value);
    }

    private TestCaseTemplate? _selectedTemplate;
    public TestCaseTemplate? SelectedTemplate
    {
        get => _selectedTemplate;
        set => SetProperty(ref _selectedTemplate, value);
    }

    private TestPlan? _selectedTestPlan;
    public TestPlan? SelectedTestPlan
    {
        get => _selectedTestPlan;
        set => SetProperty(ref _selectedTestPlan, value);
    }

    private TestCase? _selectedCase;
    public TestCase? SelectedCase
    {
        get => _selectedCase;
        set => SetProperty(ref _selectedCase, value);
    }

    private string _newCaseName = "";
    public string NewCaseName
    {
        get => _newCaseName;
        set => SetProperty(ref _newCaseName, value);
    }

    private bool _appendMode;  // false=新建, true=追加
    public bool AppendMode
    {
        get => _appendMode;
        set
        {
            SetProperty(ref _appendMode, value);
            RaisePropertyChanged(nameof(IsCreateMode));
            RaisePropertyChanged(nameof(IsAppendMode));
        }
    }
    public bool IsCreateMode => !AppendMode;
    public bool IsAppendMode => AppendMode;

    private string _generateStatus = "";
    public string GenerateStatus
    {
        get => _generateStatus;
        set => SetProperty(ref _generateStatus, value);
    }

    private bool _isGenerating;
    public bool IsGenerating
    {
        get => _isGenerating;
        set { SetProperty(ref _isGenerating, value); RaisePropertyChanged(nameof(CanGenerate)); }
    }

    private bool _hasSteps;
    public bool HasSteps
    {
        get => _hasSteps;
        set => SetProperty(ref _hasSteps, value);
    }

    #endregion

    #region 命令

    public DelegateCommand GenerateCaseCommand { get; }
    public DelegateCommand AppendCaseCommand { get; }
    public DelegateCommand RefreshCasesCommand { get; }
    public DelegateCommand SetCreateModeCommand { get; }
    public DelegateCommand SetAppendModeCommand { get; }
    public DelegateCommand ToggleModeCommand { get; }
    public DelegateCommand SavePromptsCommand { get; }
    public DelegateCommand ResetPromptsCommand { get; }
    public DelegateCommand<ToolCallStepViewModel> EditStepCommand { get; }
    public DelegateCommand<ToolCallStepViewModel> DeleteStepCommand { get; }
    public DelegateCommand<ToolCallStepViewModel> MoveUpCommand { get; }
    public DelegateCommand<ToolCallStepViewModel> MoveDownCommand { get; }
    public DelegateCommand AddStepCommand { get; }
    public DelegateCommand StartRecordCommand { get; }
    public DelegateCommand AiEnhanceCommand { get; }
    public DelegateCommand CopyStepsCommand { get; }
    public DelegateCommand ImportToTestCommand { get; }
    public DelegateCommand ClearCommand { get; }
    public DelegateCommand GenerateCsharpCodeCommand { get; }
    public DelegateCommand GenerateJavascriptCodeCommand { get; }

    #endregion

    #region ctor

    private readonly IPlaywrightCodegenService _codegen;

    private readonly IPromptService _promptService;

    private IStorageService _storageService;

    private readonly IEventAggregator _ea;

    private readonly IGenerateService _generateService;


    public CodegenViewModel(
        IPlaywrightCodegenService codegen,
        IPromptService promptService,
        IStorageService storageService,
        IEventAggregator eventAggregator,
        IGenerateService generateService,
        IStudioInterface studioInterface
        )
    {
        _codegen = codegen;

        _promptService = promptService;

        _storageService = storageService;

        _ea = eventAggregator;

        _generateService = generateService;

        SystemArchText = _promptService.GetPrompt("systemarch");

        EnhancePromptText = _promptService.GetPrompt("enhance");

        PostRulesText = _promptService.GetPrompt("postrule");

        SavePromptsCommand = new DelegateCommand(() =>
        {
            _promptService.UpdatePrompt("enhance", EnhancePromptText);
            _promptService.UpdatePrompt("postrule", PostRulesText);
            _promptService.UpdatePrompt("systemarch", SystemArchText);
            Status = "提示词已保存";
        });

        ResetPromptsCommand = new DelegateCommand(() =>
        {
            SystemArchText = _promptService.GetPrompt("systemarch");

            EnhancePromptText = _promptService.GetPrompt("enhance");

            PostRulesText = _promptService.GetPrompt("postrule");

            Status = "已恢复默认提示词";
        });

        StartRecordCommand = new DelegateCommand(
            async () => await OnStartRecord(),
            () => CanRecord)
            .ObservesProperty(() => IsBusy);

        AiEnhanceCommand = new DelegateCommand(
            async () => await OnAiEnhance(),
            () => !IsBusy && !string.IsNullOrEmpty(RawCode))
            .ObservesProperty(() => IsBusy)
            .ObservesProperty(() => RawCode);

        CopyStepsCommand = new DelegateCommand(OnCopySteps,
            () => ParsedSteps.Any())
            .ObservesCanExecute(() => HasSteps);

        ImportToTestCommand = new DelegateCommand(OnImportToTest,
            () => ParsedSteps.Any())
            .ObservesCanExecute(() => HasSteps);

        ClearCommand = new DelegateCommand(() =>
        {
            RawCode = "";
            ParsedSteps.Clear();
            Status = "已清空";
        });

        EditStepCommand = new DelegateCommand<ToolCallStepViewModel>(s =>
        {
            // 关闭其他正在编辑的行
            foreach (var step in ParsedSteps) step.IsEditing = false;
            if (s != null) s.IsEditing = true;

        });

        DeleteStepCommand = new DelegateCommand<ToolCallStepViewModel>(s =>
        {
            if (s == null) return;
            ParsedSteps.Remove(s);
            // 重新编号
            for (int i = 0; i < ParsedSteps.Count; i++)
                ParsedSteps[i].Index = i + 1;
        });

        MoveUpCommand = new DelegateCommand<ToolCallStepViewModel>(s =>
        {
            if (s == null) return;
            int idx = ParsedSteps.IndexOf(s);
            if (idx <= 0) return;
            ParsedSteps.Move(idx, idx - 1);
            ParsedSteps[idx - 1].Index = idx;
            ParsedSteps[idx].Index = idx + 1;
        });

        MoveDownCommand = new DelegateCommand<ToolCallStepViewModel>(s =>
        {
            if (s == null) return;
            int idx = ParsedSteps.IndexOf(s);
            if (idx >= ParsedSteps.Count - 1) return;
            ParsedSteps.Move(idx, idx + 1);
            ParsedSteps[idx].Index = idx + 1;
            ParsedSteps[idx + 1].Index = idx + 2;
        });

        AddStepCommand = new DelegateCommand(() =>
        {
            var step = new ToolCallStep
            {
                ToolName = "click_by_text",
                Args = new Dictionary<string, string> { ["text"] = "" },
                Comment = "新步骤"
            };
            var vm = new ToolCallStepViewModel(step, ParsedSteps.Count + 1)
            {
                IsEditing = true
            };
            ParsedSteps.Add(vm);
            HasSteps = true;
        });

        GenerateCaseCommand = new DelegateCommand(
            async () => await OnGenerateCase(),
            () => CanGenerate)
            .ObservesProperty(() => IsGenerating)
            .ObservesProperty(() => SelectedTemplate)
            .ObservesCanExecute(() => HasSteps);

        AppendCaseCommand = new DelegateCommand(
            async () => await OnAppendCase(),
            () => !IsGenerating && ParsedSteps.Any() && SelectedCase != null)
            .ObservesProperty(() => IsGenerating)
            .ObservesProperty(() => SelectedCase)
            .ObservesCanExecute(() => HasSteps);

        // 在构造函数中注册
        GenerateCsharpCodeCommand = new DelegateCommand(
            OnGenerateCsharpCode,
            () => ParsedSteps.Any())
            .ObservesCanExecute(() => HasSteps);

        GenerateJavascriptCodeCommand = new DelegateCommand(
    OnGenerateJavascriptCode,
    () => ParsedSteps.Any())
    .ObservesCanExecute(() => HasSteps);


        RefreshCasesCommand = new DelegateCommand(LoadTemplatesAndCases);

        SetCreateModeCommand = new DelegateCommand(() => AppendMode = false);

        SetAppendModeCommand = new DelegateCommand(() => AppendMode = true);

        ToggleModeCommand = new DelegateCommand(() => AppendMode = !AppendMode);

        LoadTemplatesAndCases();
    }

    #endregion

    #region  实现

    public bool CanRecord => !IsBusy;
    // ★ 2026-11-04：模板可选——不选就用内置列名，别让"没选模板"把生成按钮锁死
    public bool CanGenerate => !IsGenerating && ParsedSteps.Any();
    private void OnGenerateJavascriptCode()
    {
        if (!ParsedSteps.Any())
        {
            Status = "⚠️ 没有录制步骤，请先录制";
            return;
        }

        try
        {
            var userModel = _storageService.ConfigModel.UserConfig;

            string jsCode = _codegen.GenerateJavascriptExecutionCode(
                ParsedSteps.Select(vm => vm.Step),
                RecordUrl,
                userModel?.Username ?? "",
                userModel?.Password ?? "");

            RawCode = jsCode;
            System.Windows.Clipboard.SetText(jsCode);

            Status = $"✅ JS 执行代码已生成并复制到剪贴板（{ParsedSteps.Count} 步）";

            LogService.Instance.AddLog("Codegen",
                $"生成 JS 执行代码成功，共 {ParsedSteps.Count} 步", "success");
        }
        catch (Exception ex)
        {
            Status = $"❌ 生成 JS 失败: {ex.Message}";
            LogService.Instance.AddLog("Codegen", $"生成 JS 代码异常: {ex.Message}", "error");
        }
    }

    // 实现方法
    private void OnGenerateCsharpCode()
    {
        if (!ParsedSteps.Any())
        {
            Status = "⚠️ 没有录制步骤，请先录制";
            return;
        }

        try
        {
            var userModel = _storageService.ConfigModel.UserConfig;

            string csharpCode = _codegen.GenerateCsharpExecutionCode(
                ParsedSteps.Select(vm => vm.Step),
                RecordUrl,
                userModel?.Username ?? "",
                userModel?.Password ?? "");

            // 将生成代码写入 RawCode 区域以便查看与复制
            RawCode = csharpCode;

            // 同时复制到剪贴板
            System.Windows.Clipboard.SetText(csharpCode);

            Status = $"✅ C# 执行代码已生成并复制到剪贴板（{ParsedSteps.Count} 步）";

            LogService.Instance.AddLog("Codegen",
                $"生成 C# 执行代码成功，共 {ParsedSteps.Count} 步", "success");
        }
        catch (Exception ex)
        {
            Status = $"❌ 生成失败: {ex.Message}";
            LogService.Instance.AddLog("Codegen", $"生成 C# 代码异常: {ex.Message}", "error");
        }
    }

    private void LoadTemplatesAndCases()
    {
        RecordUrl = _storageService.ConfigModel.UserConfig.Url;

        AvailableTemplates.Clear();
        foreach (var t in _storageService.GetTestCaseTemplates())
            AvailableTemplates.Add(t);

        if (AvailableTemplates.Any() && SelectedTemplate == null)
            SelectedTemplate = AvailableTemplates[0];


        AvailableTestPlans.Clear();
        foreach (var p in _storageService.GetTestPlans())
            AvailableTestPlans.Add(p);

        if (AvailableTestPlans.Any() && SelectedTestPlan == null)
            SelectedTestPlan = AvailableTestPlans[0];

        ExistingCases.Clear();
        foreach (var c in _storageService.GetTestCases())
            ExistingCases.Add(c);

        // 默认用例名
        NewCaseName = $"录制用例_{DateTime.Now:yyMMdd_HHmm}";
    }

    private async Task OnGenerateCase()
    {
        // ★ 2026-11-04：模板可选——不选就用内置列名，别把"没选模板"当成不可生成
        if (!ParsedSteps.Any()) return;

        IsGenerating = true;

        GenerateStatus = "AI 正在根据录制步骤生成测试用例...";

        LogService.Instance.AddLog("Codegen", "开始生成测试用例", "notice");

        try
        {
            var steps = ParsedSteps.Select(vm => vm.Step).ToList();

            var result = await _generateService.GenerateFromCodegenStepsAsync(
                steps, SelectedTemplate, SelectedTestPlan,
                string.IsNullOrEmpty(NewCaseName) ? $"录制用例_{DateTime.Now:yyMMdd_HHmm}" : NewCaseName,
                CancellationToken.None);

            if (result != null)
            {
                GenerateStatus = $"生成测试用例成功: {result.Name}";
                LogService.Instance.AddLog("Codegen", $"生成测试用例成功: {result.Name}", "success");
                ExistingCases.Add(result);
                SelectedCase = result;
                // 生成后可继续追加
                AppendMode = true;
            }
            else
            {
                GenerateStatus = "生成测试用例失败，请检查日志";
                LogService.Instance.AddLog("Codegen", "生成测试用例失败", "error");
            }
        }
        finally
        {
            IsGenerating = false;
        }
    }

    private async Task OnAppendCase()
    {
        if (SelectedCase == null || !ParsedSteps.Any()) return;

        IsGenerating = true;
        GenerateStatus = $"➕ 追加录制步骤到「{SelectedCase.Name}」...";
        LogService.Instance.AddLog("Codegen", $"开始追加步骤到测试用例: {SelectedCase.Name}", "info");
        try
        {
            var steps = ParsedSteps.Select(vm => vm.Step).ToList();
            bool ok = await _generateService.AppendCodegenStepsAsync(
                SelectedCase, steps, CancellationToken.None);

            GenerateStatus = ok
                ? $"✓ 已追加 {steps.Count} 步到「{SelectedCase.Name}」"
                : "❌ 追加失败";
            LogService.Instance.AddLog("Codegen", ok
                ? $"追加步骤到测试用例成功: {SelectedCase.Name}"
                : $"追加步骤到测试用例失败: {SelectedCase.Name}", ok ? "success" : "error");
        }
        finally
        {
            IsGenerating = false;
        }
    }

    // 开始录制
    private async Task OnStartRecord()
    {
        IsBusy = true;
        _cts = new CancellationTokenSource();
        Status = "🔴 录制中... 在浏览器中操作，完成后关闭 Inspector 窗口";
        ParsedSteps.Clear();
        LogService.Instance.AddLog("Codegen", "开始录制", "info");
        try
        {

            var result = await _codegen.StartRecordingAsync(RecordUrl, SelectedBrowser, _cts.Token);

            if (!result.Success)
            {
                Status = $"❌ 录制失败: {result.Error}";
                return;
            }

            RawCode = result.RawCode;

            Status = $"✓ 录制完成，共 {result.ParsedSteps.Count} 个步骤";
            LogService.Instance.AddLog("Codegen", $"录制完成，共 {result.ParsedSteps.Count} 个步骤", "success");

            // 加载解析结果
            LoadSteps(result.ParsedSteps);

            // 自动 AI 增强
            if (AiEnhance && !string.IsNullOrEmpty(RawCode))
                await OnAiEnhance(result.LastPageHtml);
        }
        catch (OperationCanceledException)
        {
            Status = "⏹ 录制已取消";
            LogService.Instance.AddLog("Codegen", "录制已取消", "warning");
        }
        catch (Exception ex)
        {
            Status = $"❌ 异常: {ex.Message}";
            LogService.Instance.AddLog("Codegen", $"录制异常: {ex.Message}", "error");
        }
        finally
        {
            IsBusy = false;
        }
    }

    // AI 增强分析
    private async Task OnAiEnhance(string preCapturedHtml = null)
    {
        if (string.IsNullOrEmpty(RawCode)) return;

        IsBusy = true;
        Status = "🤖 AI 分析录制代码，自动优化步骤...";
        LogService.Instance.AddLog("Codegen", "开始 AI 增强", "info");
        try
        {
            // 如果有预捕获的 HTML 就用它，没有再去尝试连接（为了兼容手动点击按钮的情况）
            var html = !string.IsNullOrEmpty(preCapturedHtml)
                       ? preCapturedHtml
                       : "";

            var enhanced = await _codegen.AiEnhanceCodeAsync(
                RawCode, html, TestGoal, CancellationToken.None);

            LoadSteps(enhanced);
            Status = $"✓ AI 增强完成，共 {enhanced.Count} 个步骤";
            LogService.Instance.AddLog("Codegen", $"AI 增强完成，共 {enhanced.Count} 个步骤", "success");
        }
        catch (Exception ex)
        {
            Status = $"⚠ AI 增强失败（使用原始解析）: {ex.Message}";
            LogService.Instance.AddLog("Codegen", $"AI 增强失败: {ex.Message}", "error");
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void LoadSteps(List<ToolCallStep> steps)
    {
        ParsedSteps.Clear();
        int i = 1;
        foreach (var s in steps)
            ParsedSteps.Add(new ToolCallStepViewModel(s, i++));

        HasSteps = ParsedSteps.Any();
        RaisePropertyChanged(nameof(HasSteps));
        CopyStepsCommand.RaiseCanExecuteChanged();
        ImportToTestCommand.RaiseCanExecuteChanged();
    }

    // 复制步骤为 JSON / 导入到测试用例
    private void OnCopySteps()
    {
        var json = JsonConvert.SerializeObject(
            ParsedSteps.Select(s => new
            {
                tool = s.Step.ToolName,
                args = s.Step.Args,
                comment = s.Step.Comment
            }));

        Clipboard.SetText(json);
        Status = "✓ 已复制步骤 JSON 到剪贴板";
        LogService.Instance.AddLog("Codegen", "已复制步骤 JSON 到剪贴板", "success");
    }

    private void OnImportToTest()
    {
        // 发布事件，让 TestExecutionSidebarViewModel 接收并追加步骤
        _ea.GetEvent<ImportCodegenStepsEvent>().Publish(
            ParsedSteps.Select(s => s.Step).ToList());
        Status = "✓ 已导入到当前测试用例";
        LogService.Instance.AddLog("Codegen", "已导入步骤到当前测试用例", "success");
    }
    #endregion
}
