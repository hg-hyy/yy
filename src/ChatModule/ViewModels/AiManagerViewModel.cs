using Agent.Interfaces;
using Core.Enums;
using Core.Events;
using Core.Helpers;
using Core.Interfaces;
using Core.Models;
using Microsoft.Win32;
using ModelContextProtocol.Client;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Shared.Services;
using Core.Services;
using System.Collections.ObjectModel;
using System.IO;
using System.Net.Http;
using System.Windows;

namespace ChatModule.ViewModels;

public class AiManagerViewModel : BindableBase, IDialogAware
{
    private readonly IStorageService _storage;
    private readonly IMcpService _mcpService;
    private readonly IA2AService _a2aService;
    private readonly ISkillService _skillService;
    private readonly IStudioInterface _appContext;
    private IEventAggregator _ea;

    public string Title => "AI配置";

    private string _editingMcpHeadersJson = "";
    public string EditingMcpHeadersJson
    {
        get => _editingMcpHeadersJson;
        set
        {
            SetProperty(ref _editingMcpHeadersJson, value);
            ValidateHeadersJson(value);
        }
    }

    private string _headersJsonError = "";
    public string HeadersJsonError { get => _headersJsonError; set => SetProperty(ref _headersJsonError, value); }
    public bool HasHeadersJsonError => !string.IsNullOrEmpty(_headersJsonError);

    // ★ 2026-11-28：SSE 地址错误必须在配置面板内可见，不能只写日志
    private string _mcpUrlError = "";
    public string McpUrlError
    {
        get => _mcpUrlError;
        set { SetProperty(ref _mcpUrlError, value); RaisePropertyChanged(nameof(HasMcpUrlError)); }
    }
    public bool HasMcpUrlError => !string.IsNullOrEmpty(_mcpUrlError);

    // ★ 2026-11-28：标准 mcpServers JSON 粘贴导入
    private string _mcpPasteJson = "";
    public string McpPasteJson
    {
        get => _mcpPasteJson;
        set
        {
            SetProperty(ref _mcpPasteJson, value);
            if (HasMcpPasteError) McpPasteError = "";
        }
    }

    private string _mcpPasteError = "";
    public string McpPasteError
    {
        get => _mcpPasteError;
        set { SetProperty(ref _mcpPasteError, value); RaisePropertyChanged(nameof(HasMcpPasteError)); }
    }
    public bool HasMcpPasteError => !string.IsNullOrEmpty(_mcpPasteError);

    // ── ★ 2026-11-28：服务端知识库 HTTP 直连（不依赖 MCP / Python 脚本） ──
    private string _kbBaseUrl = "http://127.0.0.1:8010/api/v1/agent/kb";
    public string KbBaseUrl { get => _kbBaseUrl; set => SetProperty(ref _kbBaseUrl, value); }

    private string _kbDelegation = "";
    public string KbDelegation { get => _kbDelegation; set => SetProperty(ref _kbDelegation, value); }

    private string _kbApiKey = "";
    public string KbApiKey { get => _kbApiKey; set => SetProperty(ref _kbApiKey, value); }

    private string _kbTimeoutText = "90";
    public string KbTimeoutText { get => _kbTimeoutText; set => SetProperty(ref _kbTimeoutText, value); }

    private string _kbStatus = "";
    public string KbStatus
    {
        get => _kbStatus;
        set { SetProperty(ref _kbStatus, value); RaisePropertyChanged(nameof(HasKbStatus)); }
    }
    public bool HasKbStatus => !string.IsNullOrEmpty(_kbStatus);


    private void ValidateHeadersJson(string json)
    {
        HeadersJsonError = "";
        if (string.IsNullOrWhiteSpace(json)) { RaisePropertyChanged(nameof(HasHeadersJsonError)); return; }
        try
        {
            var obj = JObject.Parse(json);
            // 校验是否全是简单键值对
            if (obj.Properties().Any(p => p.Value.Type is JTokenType.Object or JTokenType.Array))
                HeadersJsonError = "Header 的值必须是字符串";
        }
        catch { HeadersJsonError = "JSON 格式错误"; }
        RaisePropertyChanged(nameof(HasHeadersJsonError));
    }

    public List<string> PresetModelNames { get; } = new()
    {
        "DeepSeek-V3.2", "gpt-4o", "qwen-max", "GLM-4", "glm-5.1"
    };

    public ObservableCollection<string> AiModelConfigNames { get; set; } = new();
    public ObservableCollection<ModelListItem> ModelItems { get; } = new();
    public ObservableCollection<McpListItem> McpItems { get; } = new();
    public ObservableCollection<A2AListItem> A2AItems { get; } = new();
    public ObservableCollection<SkillListItem> SkillItems { get; } = new();

    #region AI Model

    // 提供给前端 ComboBox 绑定的任务类型列表
    public List<AiTaskType> AvailableTaskTypes { get; } =
        Enum.GetValues(typeof(AiTaskType)).Cast<AiTaskType>().ToList();

    /// <summary>★ 2026-12-07：接口协议（OpenAI 兼容 / Gemini 原生 / Anthropic 原生）。</summary>
    public List<AiProtocol> AvailableProtocols { get; } =
        Enum.GetValues(typeof(AiProtocol)).Cast<AiProtocol>().ToList();

    private AiProtocol _protocol = AiProtocol.OpenAI;
    public AiProtocol Protocol
    {
        get => _protocol;
        set
        {
            if (!SetProperty(ref _protocol, value)) return;

            // 端点还停在"某个协议的默认值"上时跟着换 —— 否则用户选了 Gemini、
            // 端点却仍是 api.openai.com，报错只会是 401/404，看不出是协议与端点错配。
            var defaults = Enum.GetValues(typeof(AiProtocol)).Cast<AiProtocol>()
                .Select(p => p.DefaultEndpoint()).ToList();
            if (string.IsNullOrWhiteSpace(EndPoint)
                || defaults.Contains(EndPoint.Trim(), StringComparer.OrdinalIgnoreCase))
            {
                EndPoint = value.DefaultEndpoint();
            }
        }
    }

    private AiTaskType _taskType = AiTaskType.General;
    public AiTaskType TaskType
    {
        get => _taskType;
        set => SetProperty(ref _taskType, value);
    }

    private bool _isActive;
    public bool IsActive
    {
        get => _isActive;
        set => SetProperty(ref _isActive, value);
    }


    private bool _isPasswordVisible;
    public bool IsPasswordVisible
    {
        get => _isPasswordVisible;
        set => SetProperty(ref _isPasswordVisible, value);
    }

    private string _aiModelConfigName = "";
    public string AiModelConfigName
    {
        get => _aiModelConfigName;
        set => SetProperty(ref _aiModelConfigName, value);
    }

    private string _modelName = "";
    public string ModelName
    {
        get => _modelName;
        set => SetProperty(ref _modelName, value);
    }

    private string _endPoint = "";
    public string EndPoint
    {
        get => _endPoint;
        set => SetProperty(ref _endPoint, value);
    }

    private string _apiKey = "";
    public string ApiKey
    {
        get => _apiKey;
        set => SetProperty(ref _apiKey, value);
    }

    private string _description = "";
    public string Description
    {
        get => _description;
        set => SetProperty(ref _description, value);
    }

    // ── ★ 2026-11-14：预算可配（全部用字符串承载：界面上「留空」= 用默认值，
    //    用 int 绑定时空串会触发绑定错误并静默回写 0，反而更难排查）──────────────

    /// <summary>单次输出上限（token）。留空 = 按模型名分档（GLM 32768 / 其他 8192）。</summary>
    private string _maxOutputTokensText = "";
    public string MaxOutputTokensText
    {
        get => _maxOutputTokensText;
        set => SetProperty(ref _maxOutputTokensText, value);
    }

    /// <summary>回放历史条数上限。留空 = 60。</summary>
    private string _historyMessageLimitText = "";
    public string HistoryMessageLimitText
    {
        get => _historyMessageLimitText;
        set => SetProperty(ref _historyMessageLimitText, value);
    }

    /// <summary>回放历史字符预算。留空 = 12000。</summary>
    private string _historyCharBudgetText = "";
    public string HistoryCharBudgetText
    {
        get => _historyCharBudgetText;
        set => SetProperty(ref _historyCharBudgetText, value);
    }

    /// <summary>提前轮换触发比例（%）。留空 = 75；100 = 关闭。</summary>
    private string _historyRotationTriggerPercentText = "";
    public string HistoryRotationTriggerPercentText
    {
        get => _historyRotationTriggerPercentText;
        set => SetProperty(ref _historyRotationTriggerPercentText, value);
    }

    // ── ★ 2026-11-14：压缩管线四道闸（留空 = 默认 7 / 16384 / 10 / 32768）────────

    /// <summary>工具结果折叠阈值（消息数）。</summary>
    private string _compactionToolResultMessagesText = "";
    public string CompactionToolResultMessagesText
    {
        get => _compactionToolResultMessagesText;
        set => SetProperty(ref _compactionToolResultMessagesText, value);
    }

    /// <summary>LLM 摘要触发阈值（token）。</summary>
    private string _compactionSummarizeTokensText = "";
    public string CompactionSummarizeTokensText
    {
        get => _compactionSummarizeTokensText;
        set => SetProperty(ref _compactionSummarizeTokensText, value);
    }

    /// <summary>滑动窗口保留轮数。</summary>
    private string _compactionSlidingTurnsText = "";
    public string CompactionSlidingTurnsText
    {
        get => _compactionSlidingTurnsText;
        set => SetProperty(ref _compactionSlidingTurnsText, value);
    }

    /// <summary>紧急截断阈值（token）。填得比摘要阈值小会被自动抬到 摘要×2。</summary>
    private string _compactionTruncateTokensText = "";
    public string CompactionTruncateTokensText
    {
        get => _compactionTruncateTokensText;
        set => SetProperty(ref _compactionTruncateTokensText, value);
    }

    /// <summary>把界面输入解析成「有效正整数或 null（= 用默认值）」；0/负数/乱码一律视为未填。</summary>
    private static int? ParseOptionalPositive(string? text)
        => int.TryParse((text ?? "").Trim(), out var value) && value > 0 ? value : null;

    private string _modelFormTitle = "新增模型";
    public string ModelFormTitle
    {
        get => _modelFormTitle;
        set => SetProperty(ref _modelFormTitle, value);
    }

    private bool _isModelNameEnabled = true;
    public bool IsModelNameEnabled
    {
        get => _isModelNameEnabled;
        set => SetProperty(ref _isModelNameEnabled, value);
    }

    private ModelListItem? _selectedModel;
    public ModelListItem? SelectedModel
    {
        get => _selectedModel;
        set => SetProperty(ref _selectedModel, value);
    }

    #endregion

    // ── Tab 状态 ─────
    private bool _isModelTab = true;
    public bool IsModelTab
    {
        get => _isModelTab;
        set
        {
            SetProperty(ref _isModelTab, value);
            if (value) IsMcpTab = false;
            if (value) IsSkillTab = false;
            if (value) IsA2ATab = false;
            if (value) IsAgUiTab = false;
            UpdateEditorVisibility();
        }
    }
    private bool _isMcpTab;
    public bool IsMcpTab
    {
        get => _isMcpTab;
        set
        {
            SetProperty(ref _isMcpTab, value);
            if (value) IsSkillTab = false;
            if (value) IsModelTab = false;
            if (value) IsA2ATab = false;
            if (value) IsAgUiTab = false;
            UpdateEditorVisibility();
        }
    }

    private bool _isSkillTab;
    public bool IsSkillTab
    {
        get => _isSkillTab;
        set
        {
            SetProperty(ref _isSkillTab, value);
            if (value) IsMcpTab = false;
            if (value) IsModelTab = false;
            if (value) IsA2ATab = false;
            if (value) IsAgUiTab = false;
            UpdateEditorVisibility();
        }
    }

    private bool _isA2ATab;
    public bool IsA2ATab
    {
        get => _isA2ATab;
        set
        {
            SetProperty(ref _isA2ATab, value);
            if (value) IsMcpTab = false;
            if (value) IsModelTab = false;
            if (value) IsSkillTab = false;
            if (value) IsAgUiTab = false;
            UpdateEditorVisibility();
        }
    }

    // ── 2026-12-03：AG-UI（独立 AgentHost 管理）tab ────
    private bool _isAgUiTab;
    public bool IsAgUiTab
    {
        get => _isAgUiTab;
        set
        {
            SetProperty(ref _isAgUiTab, value);
            if (value)
            {
                IsMcpTab = false;
                IsModelTab = false;
                IsSkillTab = false;
                IsA2ATab = false;
                _ = RefreshAgUiAsync();
            }
            UpdateEditorVisibility();
        }
    }

    // ── 编辑器可见性 ─
    private bool _isModelEditorVisible;
    public bool IsModelEditorVisible { get => _isModelEditorVisible; set => SetProperty(ref _isModelEditorVisible, value); }

    private bool _isMcpEditorVisible;
    public bool IsMcpEditorVisible { get => _isMcpEditorVisible; set => SetProperty(ref _isMcpEditorVisible, value); }

    private bool _isSkillEditorVisible;
    public bool IsSkillEditorVisible { get => _isSkillEditorVisible; set => SetProperty(ref _isSkillEditorVisible, value); }

    private bool _isA2AEditorVisible;
    public bool IsA2AEditorVisible { get => _isA2AEditorVisible; set => SetProperty(ref _isA2AEditorVisible, value); }

    private bool _isEmptyState = true;
    public bool IsEmptyState { get => _isEmptyState; set => SetProperty(ref _isEmptyState, value); }

    // ── MCP 编辑状态 
    private McpListItem? _selectedMcp;

    private SkillModel _editingMcp = new();
    public SkillModel EditingMcp { get => _editingMcp; set => SetProperty(ref _editingMcp, value); }

    private bool _isStdioTransport = true;
    public bool IsStdioTransport
    {
        get => _isStdioTransport;
        set { SetProperty(ref _isStdioTransport, value); if (value) IsSseTransport = false; }
    }

    private bool _isSseTransport;
    public bool IsSseTransport
    {
        get => _isSseTransport;
        set { SetProperty(ref _isSseTransport, value); if (value) IsStdioTransport = false; }
    }

    private string _editingMcpArgs = "";
    public string EditingMcpArgs
    {
        get => _editingMcpArgs;
        set => SetProperty(ref _editingMcpArgs, value);
    }

    private string _editingMcpEnvJson = string.Empty;
    public string EditingMcpEnvJson
    {
        get => _editingMcpEnvJson;
        set
        {
            SetProperty(ref _editingMcpEnvJson, value);
            ValidateEnvJson(value);
        }
    }

    private string _envJsonError = "";
    public string EnvJsonError { get => _envJsonError; set => SetProperty(ref _envJsonError, value); }
    public bool HasEnvJsonError => !string.IsNullOrEmpty(_envJsonError);

    private string _commandDetectResult = "";
    public string CommandDetectResult { get => _commandDetectResult; set => SetProperty(ref _commandDetectResult, value); }
    public bool HasCommandDetectResult => !string.IsNullOrEmpty(_commandDetectResult);
    public string CommandDetectColor => _commandDetectResult.StartsWith("✅") ? "#A6E3A1" : "#F38BA8";

    // 已连接时的工具列表
    public ObservableCollection<McpClientTool> McpToolList { get; } = new();
    public bool HasMcpTools => McpToolList.Any();

    // ── A2A 编辑状态
    private A2AListItem? _selectedA2A;

    private A2AAgentConfig _editingA2A = new();
    public A2AAgentConfig EditingA2A { get => _editingA2A; set => SetProperty(ref _editingA2A, value); }

    public List<string> A2ABindingOptions { get; } = new() { "auto", "http-json", "json-rpc" };

    private string _a2aHeadersJson = "";
    public string A2AHeadersJson
    {
        get => _a2aHeadersJson;
        set
        {
            SetProperty(ref _a2aHeadersJson, value);
            ValidateA2AHeadersJson(value);
        }
    }

    private string _a2aHeadersJsonError = "";
    public string A2AHeadersJsonError
    {
        get => _a2aHeadersJsonError;
        set
        {
            SetProperty(ref _a2aHeadersJsonError, value);
            RaisePropertyChanged(nameof(HasA2AHeadersJsonError));
        }
    }
    public bool HasA2AHeadersJsonError => !string.IsNullOrEmpty(_a2aHeadersJsonError);

    private string _a2aTestResult = "";
    public string A2ATestResult
    {
        get => _a2aTestResult;
        set
        {
            SetProperty(ref _a2aTestResult, value);
            RaisePropertyChanged(nameof(HasA2ATestResult));
            RaisePropertyChanged(nameof(A2ATestColor));
        }
    }
    public bool HasA2ATestResult => !string.IsNullOrEmpty(_a2aTestResult);
    public string A2ATestColor => _a2aTestResult.StartsWith("✅") ? "#A6E3A1" : "#F38BA8";

    private bool _isA2ATesting;
    public bool IsA2ATesting
    {
        get => _isA2ATesting;
        set
        {
            SetProperty(ref _isA2ATesting, value);
            RaisePropertyChanged(nameof(A2ATestButtonText));
        }
    }
    public string A2ATestButtonText => IsA2ATesting ? "检测中..." : "🔗 测试连接";

    // ── Skill 编辑状态 
    private SkillListItem? _selectedSkill;

    private SkillModel _editingSkill = new();
    public SkillModel EditingSkill { get => _editingSkill; set => SetProperty(ref _editingSkill, value); }

    private string _editingToolDefJson = "";
    public string EditingToolDefJson
    {
        get => _editingToolDefJson;
        set { SetProperty(ref _editingToolDefJson, value); ValidateToolDefJson(value); }
    }

    private string _toolDefJsonError = "";
    public string ToolDefJsonError { get => _toolDefJsonError; set => SetProperty(ref _toolDefJsonError, value); }
    public bool HasToolDefJsonError => !string.IsNullOrEmpty(_toolDefJsonError);

    private bool _isFileReference;
    public bool IsFileReference { get => _isFileReference; set { SetProperty(ref _isFileReference, value); RaisePropertyChanged(nameof(IsInlineScript)); } }
    public bool IsInlineScript => !_isFileReference;

    public bool IsScriptSkill => EditingSkill.ImplementationType?.ToUpper() is "PYTHON" or "POWERSHELL" or "BAT" or "JAVASCRIPT" or "NODE";
    public bool IsMarkdownSkill => EditingSkill.ImplementationType?.ToUpper() == "MARKDOWN";

    private string _skillTestResult = "";
    public string SkillTestResult { get => _skillTestResult; set => SetProperty(ref _skillTestResult, value); }
    public bool HasTestResult => !string.IsNullOrEmpty(_skillTestResult);

    public List<string> ImplementationTypes { get; } = new()
    {
        "PYTHON", "POWERSHELL", "BAT", "JAVASCRIPT", "MARKDOWN", "MCP", "INTERNAL"
    };

    // ── 命令
    public DelegateCommand AddModelCommand { get; }
    public DelegateCommand TogglePasswordCommand { get; }
    public DelegateCommand<ModelListItem> SetActiveModelCommand { get; }
    public DelegateCommand<ModelListItem> SelectModelCommand { get; }
    public DelegateCommand<ModelListItem> DeleteModelCommand { get; }
    public DelegateCommand<ModelListItem> EditModelCommand { get; }

    public DelegateCommand CancelCommand { get; }
    public DelegateCommand AddMcpCommand { get; }
    public DelegateCommand ImportMcpJsonCommand { get; }
    public DelegateCommand SaveKbConfigCommand { get; }
    public DelegateCommand TestKbConnectionCommand { get; }
    public DelegateCommand AddSkillCommand { get; }
    public DelegateCommand SaveModelCommand { get; }
    public DelegateCommand SaveMcpCommand { get; }
    public DelegateCommand SaveSkillCommand { get; }
    public DelegateCommand ReloadMcpToolsCommand { get; }
    public DelegateCommand ToggleEditingMcpCommand { get; }
    public DelegateCommand BrowseExeCommand { get; }
    public DelegateCommand DetectCommandCommand { get; }
    public DelegateCommand SelectScriptCommand { get; }
    public DelegateCommand OpenScriptsFolderCommand { get; }
    public DelegateCommand InputToolDefCommand { get; }
    public DelegateCommand FormatToolDefCommand { get; }
    public DelegateCommand TestSkillCommand { get; }
    public DelegateCommand<McpListItem> SelectMcpCommand { get; }
    public DelegateCommand<McpListItem> ToggleMcpCommand { get; }
    public DelegateCommand<McpListItem> DeleteMcpCommand { get; }
    public DelegateCommand AddA2ACommand { get; }
    public DelegateCommand SaveA2ACommand { get; }
    public DelegateCommand TestA2ACommand { get; }
    public DelegateCommand<A2AListItem> SelectA2ACommand { get; }
    public DelegateCommand<A2AListItem> ToggleA2ACommand { get; }
    public DelegateCommand<A2AListItem> DeleteA2ACommand { get; }
    public DelegateCommand<SkillListItem> SelectSkillCommand { get; }
    public DelegateCommand<SkillListItem> ToggleSkillEnabledCommand { get; }
    public DelegateCommand<SkillListItem> DeleteSkillCommand { get; }

    public AiManagerViewModel(
        IEventAggregator eventAggregator,
        IStorageService storage,
        IMcpService mcpService,
        IA2AService a2aService,
        ISkillService skillService,
        IStudioInterface appContext)
    {
        _storage = storage;
        _mcpService = mcpService;
        _a2aService = a2aService;
        _skillService = skillService;
        _appContext = appContext;
        _ea = eventAggregator;

        CancelCommand = new DelegateCommand(OnCancel);
        AddModelCommand = new DelegateCommand(OnAddModel);
        AddMcpCommand = new DelegateCommand(OnAddMcp);
        ImportMcpJsonCommand = new DelegateCommand(OnImportMcpJson);
        SaveKbConfigCommand = new DelegateCommand(OnSaveKbConfig);
        TestKbConnectionCommand = new DelegateCommand(async () => await OnTestKbConnectionAsync());
        AddSkillCommand = new DelegateCommand(OnAddSkill);
        SaveModelCommand = new DelegateCommand(async () => await OnSaveModelAsync());
        SaveMcpCommand = new DelegateCommand(async () => await OnSaveMcpAsync());
        SaveSkillCommand = new DelegateCommand(OnSaveSkill);
        ReloadMcpToolsCommand = new DelegateCommand(async () => await OnReloadMcpToolsAsync());
        ToggleEditingMcpCommand = new DelegateCommand(async () => await OnToggleEditingMcpAsync());
        BrowseExeCommand = new DelegateCommand(OnBrowseExe);
        DetectCommandCommand = new DelegateCommand(OnDetectCommand);
        SelectScriptCommand = new DelegateCommand(OnSelectScript);
        OpenScriptsFolderCommand = new DelegateCommand(OnOpenScriptsFolder);
        InputToolDefCommand = new DelegateCommand(OnInputToolDef);
        FormatToolDefCommand = new DelegateCommand(OnFormatToolDef);
        TestSkillCommand = new DelegateCommand(async () => await OnTestSkillAsync());

        SelectMcpCommand = new DelegateCommand<McpListItem>(OnSelectMcp);
        ToggleMcpCommand = new DelegateCommand<McpListItem>(async item => await OnToggleMcpAsync(item));
        DeleteMcpCommand = new DelegateCommand<McpListItem>(async item => await OnDeleteMcpAsync(item));

        AddA2ACommand = new DelegateCommand(OnAddA2A);
        SaveA2ACommand = new DelegateCommand(async () => await OnSaveA2AAsync());
        TestA2ACommand = new DelegateCommand(async () => await OnTestA2AAsync());
        SelectA2ACommand = new DelegateCommand<A2AListItem>(OnSelectA2A);
        ToggleA2ACommand = new DelegateCommand<A2AListItem>(OnToggleA2A);
        DeleteA2ACommand = new DelegateCommand<A2AListItem>(async item => await OnDeleteA2AAsync(item));
        SelectSkillCommand = new DelegateCommand<SkillListItem>(OnSelectSkill);
        ToggleSkillEnabledCommand = new DelegateCommand<SkillListItem>(OnToggleSkillEnabled);
        DeleteSkillCommand = new DelegateCommand<SkillListItem>(OnDeleteSkill);


        InitAgUiCommands();
        TogglePasswordCommand = new DelegateCommand(() => IsPasswordVisible = !IsPasswordVisible);
        SetActiveModelCommand = new DelegateCommand<ModelListItem>(OnSetActiveModel);
        SelectModelCommand = new DelegateCommand<ModelListItem>(OnSelectModel);
        DeleteModelCommand = new DelegateCommand<ModelListItem>(OnDeleteModel);
        EditModelCommand = new DelegateCommand<ModelListItem>(OnEditModel);

        LoadAll();
        SubscribeEvents();
    }

    // 加载
    private void LoadAll()
    {
        LoadModelItems();
        LoadMcpItems();
        LoadKbConfig();
        LoadA2AItems();
        LoadSkillItems();
    }


    #region Model

    private void LoadModelItems()
    {
        ModelItems.Clear();
        var aiModels = _storage.ConfigModel.AiModels;

        // 历史配置可能同类型多激活（旧版无单激活约束）：开屏归一，仅在有残留时落盘
        int activeBefore = aiModels.Values.Count(m => m.IsActive);
        AiModelResolver.NormalizeActiveModels(aiModels);
        if (aiModels.Values.Count(m => m.IsActive) < activeBefore)
            _storage.SaveAppConfig("Ai模型");

        foreach (var kv in aiModels)
        {
            ModelItems.Add(new ModelListItem
            {
                ConfigName = kv.Key,
                Ai = kv.Value,
                IsSelected = false
            });
        }
    }


    private void OnSetActiveModel(ModelListItem item)
    {
        if (item == null) return;

        var targetTaskType = item.Ai.TaskType;

        // 1. 激活目标模型（同类型互斥，单一真源 AiModelResolver.Activate）
        AiModelResolver.Activate(_storage.ConfigModel.AiModels, item.ConfigName, targetTaskType);

        // 2. 保存到本地配置
        _storage.SaveAppConfig("Ai模型");

        // 3. 通知模型变更（GenerateService 等按新激活模型重置缓存 agent）
        _ea.GetEvent<AiModelChangedEvent>().Publish();

        // 4. 重新加载列表以刷新 UI (更新 Active 绿色圆点标签)
        LoadModelItems();

        // 5. 自动在右侧面板中选中刚才激活的项
        var reloadedItem = ModelItems.FirstOrDefault(x => x.ConfigName == item.ConfigName);
        if (reloadedItem != null)
        {
            OnSelectModel(reloadedItem);
        }

        LogService.Instance.AddLog("AiManagerView", $"已将 {item.ConfigName} 设为 {targetTaskType} 类型的激活模型", "success");
    }

    private void OnSelectModel(ModelListItem item)
    {
        DeselectAll();
        item.IsSelected = true;
        SelectedModel = item;

        AiModelConfigName = item.ConfigName; // 加载配置名
        ModelName = item.Ai.Model;
        // ★ 2026-12-07：先协议后端点（Protocol 的 setter 会在端点为空/是默认值时改端点）
        Protocol = item.Ai.Protocol;
        EndPoint = item.Ai.Endpoint;
        ApiKey = item.Ai.ApiKey;

        // 【新增】填充类型和激活状态
        TaskType = item.Ai.TaskType;
        IsActive = item.Ai.IsActive;
        Description = item.Ai.Description;

        // ★ 2026-11-14：预算（留空显示为空，代表「按默认值」）
        MaxOutputTokensText = item.Ai.MaxOutputTokens?.ToString() ?? "";
        HistoryMessageLimitText = item.Ai.HistoryMessageLimit?.ToString() ?? "";
        HistoryCharBudgetText = item.Ai.HistoryCharBudget?.ToString() ?? "";
        HistoryRotationTriggerPercentText = item.Ai.HistoryRotationTriggerPercent?.ToString() ?? "";
        CompactionToolResultMessagesText = item.Ai.CompactionToolResultMessages?.ToString() ?? "";
        CompactionSummarizeTokensText = item.Ai.CompactionSummarizeTokens?.ToString() ?? "";
        CompactionSlidingTurnsText = item.Ai.CompactionSlidingTurns?.ToString() ?? "";
        CompactionTruncateTokensText = item.Ai.CompactionTruncateTokens?.ToString() ?? "";


        ModelFormTitle = "模型配置";
        IsModelNameEnabled = false;
        IsModelEditorVisible = true;
        IsMcpEditorVisible = false;
        IsSkillEditorVisible = false;
        IsEmptyState = false;
    }

    private void OnAddModel()
    {
        DeselectAll();
        IsModelTab = true;
        AiModelConfigName = "";
        ModelName = "";
        Protocol = AiProtocol.OpenAI;
        EndPoint = AiProtocol.OpenAI.DefaultEndpoint();
        ApiKey = "";
        ModelFormTitle = "新增模型";
        IsModelNameEnabled = true;

        // 【新增】初始化默认值
        // ★ 2026-11-14：默认任务类型改为 Chat —— 产品的主场景是对话，
        //   新建模型通常就是为了让对话用上，默认 General 会让用户多一步改类型。
        TaskType = AiTaskType.Chat;
        IsActive = false;
        Description = "";

        // ★ 2026-11-14：新配置默认「跟随默认值」，不预设数字（避免把 8192 写死进配置）
        MaxOutputTokensText = "";
        HistoryMessageLimitText = "";
        HistoryCharBudgetText = "";
        HistoryRotationTriggerPercentText = "";
        CompactionToolResultMessagesText = "";
        CompactionSummarizeTokensText = "";
        CompactionSlidingTurnsText = "";
        CompactionTruncateTokensText = "";

        IsModelEditorVisible = true;
        IsMcpEditorVisible = false;
        IsSkillEditorVisible = false;
        IsEmptyState = false;
    }

    private void OnEditModel(ModelListItem item)
    {
        OnSelectModel(item);
    }

    private void OnDeleteModel(ModelListItem item)
    {
        var name = _storage.ConfigModel.AiModels.FirstOrDefault(x => x.Value == item.Ai).Key;
        if (string.IsNullOrEmpty(name)) return;

        if (MessageBox.Show($"确定删除模型 {name}?", "确认", MessageBoxButton.YesNo) == MessageBoxResult.Yes)
        {
            var deletedType = item.Ai.TaskType;
            var wasActive = item.Ai.IsActive;

            _storage.ConfigModel.AiModels.Remove(name);

            // 删除的是激活模型时，自动提拔同类型首个剩余模型，
            // 保证该任务类型仍有且仅有一个激活模型（resolver 兜底之外的用户体验保障）
            if (wasActive)
            {
                var firstOfType = _storage.ConfigModel.AiModels
                    .FirstOrDefault(kv => kv.Value.TaskType == deletedType);
                if (firstOfType.Value != null)
                    firstOfType.Value.IsActive = true;
            }

            _storage.SaveAppConfig("Ai模型");
            LoadModelItems();

            _ea.GetEvent<AiModelChangedEvent>().Publish();
            _ea.GetEvent<SaveAiConfigEvent>().Publish("删除模型");
            LogService.Instance.AddLog("AiManagerView", $"模型 {name} 已删除", "success");

            if (AiModelConfigName == name)
            {
                IsEmptyState = true;
                IsModelEditorVisible = false;
            }
        }
    }

    private async Task OnSaveModelAsync()
    {
        if (string.IsNullOrWhiteSpace(AiModelConfigName)) return;

        // 1. 更新或新建模型对象
        var aiModel = new AiModel
        {
            Protocol = Protocol,
            ApiKey = ApiKey,
            Model = ModelName,
            Endpoint = EndPoint,
            TaskType = TaskType,
            IsActive = IsActive,
            Description= Description,

            // ★ 2026-11-14：预算（留空 = null = 用 AiModelLimits 的默认值）
            MaxOutputTokens = ParseOptionalPositive(MaxOutputTokensText),
            HistoryMessageLimit = ParseOptionalPositive(HistoryMessageLimitText),
            HistoryCharBudget = ParseOptionalPositive(HistoryCharBudgetText),
            HistoryRotationTriggerPercent = ParseOptionalPositive(HistoryRotationTriggerPercentText),
            CompactionToolResultMessages = ParseOptionalPositive(CompactionToolResultMessagesText),
            CompactionSummarizeTokens = ParseOptionalPositive(CompactionSummarizeTokensText),
            CompactionSlidingTurns = ParseOptionalPositive(CompactionSlidingTurnsText),
            CompactionTruncateTokens = ParseOptionalPositive(CompactionTruncateTokensText),
        };

        _storage.ConfigModel.AiModels[AiModelConfigName] = aiModel;

        // 2. 单激活不变量（每个 AiTaskType 只能激活一个）：
        //    勾选激活 → 同类型互斥（Activate）；未勾选 → 仅清历史多激活残留（Normalize）
        if (IsActive)
            AiModelResolver.Activate(_storage.ConfigModel.AiModels, AiModelConfigName, TaskType);
        else
            AiModelResolver.NormalizeActiveModels(_storage.ConfigModel.AiModels);

        // 3. 维护 LastModelName
        if (string.IsNullOrEmpty(_storage.ConfigModel.LastModelName) ||
            _storage.ConfigModel.AiModels.Count == 1)
        {
            _storage.ConfigModel.LastModelName = AiModelConfigName;
        }

        _storage.SaveAppConfig("Ai模型");

        // 4. 通知模型变更（GenerateService 重置缓存 agent，按新类型/新模型重建）
        _ea.GetEvent<AiModelChangedEvent>().Publish();

        _ea.GetEvent<SaveAiConfigEvent>().Publish("保存模型");
        LogService.Instance.AddLog("AiManagerView", $"模型 {AiModelConfigName} 已保存", "success");

        LoadModelItems();
        IsModelNameEnabled = false;
        ModelFormTitle = "编辑模型";
    }
    #endregion

    #region mcp

    private void LoadMcpItems()
    {
        // 记住当前选中的 skillId，刷新后恢复选中状态
        string? selectedId = _selectedMcp?.Skill.Id;

        McpItems.Clear();

        var skills = _storage.GetSkills()
            .Where(s => s.ImplementationType?.ToUpper() == "MCP" && s.McpServer != null);

        foreach (var skill in skills)
        {
            var item = new McpListItem { Skill = skill };

            // ✅ 修复1：用 IMcpService.IsServerRunning(skillId) 精确判断
            item.Status = _mcpService.IsServerRunning(skill.Id)
                ? McpServerStatus.Running
                : McpServerStatus.Stopped;

            McpItems.Add(item);
        }

        // 恢复选中状态
        if (selectedId != null)
        {
            var toSelect = McpItems.FirstOrDefault(i => i.Skill.Id == selectedId);
            if (toSelect != null)
            {
                toSelect.IsSelected = true;
                _selectedMcp = toSelect;
            }
        }
    }

    // ── 只显示当前选中服务器的工具 ──────
    private void LoadMcpEditor(SkillModel skill, McpListItem? item)
    {
        EditingMcp = CloneSkill(skill);

        IsStdioTransport = skill.McpServer?.Transport?.ToLower() != "sse";
        IsSseTransport = !IsStdioTransport;
        McpUrlError = "";

        EditingMcpArgs = skill.McpServer?.Args != null
            ? string.Join("\n", skill.McpServer.Args)
            : "";

        EditingMcpHeadersJson = skill.McpServer?.Headers?.Count > 0
       ? JsonConvert.SerializeObject(skill.McpServer.Headers, Formatting.Indented)
       : "";

        EditingMcpEnvJson = skill.McpServer?.Env?.Count > 0
            ? JsonConvert.SerializeObject(skill.McpServer.Env, Formatting.Indented)
            : "";
        // 只取当前 skillId 对应的工具，不取全部
        McpToolList.Clear();
        if (item != null && _mcpService.IsServerRunning(skill.Id))
        {
            var tools = _mcpService.GetToolsForServer(skill.Id);
            foreach (var t in tools) McpToolList.Add(t);
        }
        RaisePropertyChanged(nameof(HasMcpTools));

        IsMcpEditorVisible = true;
        IsSkillEditorVisible = false;
        IsEmptyState = false;
    }

    // ── 启动后刷新工具列表
    private async Task StartMcpAsync(McpListItem item)
    {
        item.Status = McpServerStatus.Starting;
        item.ErrorMessage = "";
        try
        {
            await _mcpService.StartServerAsync(item.Skill);
            item.Status = McpServerStatus.Running;

            // 如果当前正在查看这个服务器，刷新工具列表
            if (_selectedMcp?.Skill.Id == item.Skill.Id)
            {
                McpToolList.Clear();
                foreach (var t in _mcpService.GetToolsForServer(item.Skill.Id))
                    McpToolList.Add(t);
                RaisePropertyChanged(nameof(HasMcpTools));
            }



            LogService.Instance.AddLog("McpManager", $"启动成功: {item.Name}", "success");
        }
        catch (Exception ex)
        {
            item.Status = McpServerStatus.Error;
            item.ErrorMessage = ex.Message;
            LogService.Instance.AddLog("McpManager", $"启动失败 [{item.Name}]: {ex.Message}", "error");
        }
    }

    private async Task StopMcpAsync(McpListItem item)
    {
        try
        {
            await _mcpService.StopServerAsync(item.Skill.Id);
            item.Status = McpServerStatus.Stopped;
            item.ErrorMessage = "";

            // 清空工具列表
            if (_selectedMcp?.Skill.Id == item.Skill.Id)
            {
                McpToolList.Clear();
                RaisePropertyChanged(nameof(HasMcpTools));
            }
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("McpManager",
                $"停止失败 [{item.Name}]: {ex.Message}", "error");
        }
    }

    // ── 初始化完成后刷新 UI 状态 ───
    private void SubscribeEvents()
    {
        _ea.GetEvent<McpInitializedEvent>().Subscribe(() =>
        {
            Application.Current.Dispatcher.Invoke(() =>
            {
                // ✅ MCP 初始化完成后，刷新列表（状态可能已变化）
                LoadMcpItems();
                LogService.Instance.AddLog("McpManager",
                    "MCP 初始化完成，已刷新服务器状态", "info");
            });
        }, ThreadOption.UIThread, keepSubscriberReferenceAlive: true);
    }

    private void LoadSkillItems()
    {
        SkillItems.Clear();
        var skills = _storage.GetSkills()
            .Where(s => s.ImplementationType?.ToUpper() != "MCP");

        foreach (var skill in skills)
        {
            SkillItems.Add(new SkillListItem
            {
                Skill = skill,
                IsEnabled = skill.IsEnabled
            });
        }
    }

    // ── MCP 操作
    private void OnAddMcp()
    {
        IsMcpTab = true;
        var newSkill = new SkillModel
        {
            Id = "skill_mcp_" + Guid.NewGuid().ToString("N")[..8],
            Name = "新 MCP 服务器",
            ImplementationType = "MCP",
            IsEnabled = true,
            McpServer = new McpServerConfig { Transport = "stdio" }
        };

        DeselectAll();
        LoadMcpEditor(newSkill, null);
    }

    /// <summary>
    /// 粘贴标准 mcpServers JSON 后一键导入：同名服务器更新配置，避免重复粘贴产生多条。
    /// 解析层不写日志，这里也只记名字和条数，防止 Header 里的 token 落到日志里。
    /// </summary>
    private void OnImportMcpJson()
    {
        McpPasteError = "";
        var (ok, entries, error) = McpConfigPasteParser.Parse(McpPasteJson);
        if (!ok || entries.Count == 0)
        {
            McpPasteError = string.IsNullOrEmpty(error) ? "未识别到可导入的服务器" : error;
            return;
        }

        var savedIds = new List<string>();
        foreach (var entry in entries)
        {
            var existing = _storage.GetSkills().FirstOrDefault(s =>
                s.ImplementationType?.Equals("MCP", StringComparison.OrdinalIgnoreCase) == true &&
                string.Equals(s.Name, entry.Name, StringComparison.OrdinalIgnoreCase));

            var skill = existing ?? new SkillModel
            {
                Id = "skill_mcp_" + Guid.NewGuid().ToString("N")[..8]
            };
            skill.Name = entry.Name;
            skill.ImplementationType = "MCP";
            skill.IsEnabled = true;
            skill.McpServer = new McpServerConfig
            {
                Transport = entry.Transport,
                Command = entry.Command,
                Args = entry.Args,
                Url = entry.Url,
                Env = entry.Env,
                Headers = entry.Headers
            };

            _storage.SaveSkill(skill);
            savedIds.Add(skill.Id);
        }

        // ★ 保留粘贴的 JSON：用户可在同一文本框核对/微调后再次解析；
        //   自动清空会让"还没点解析就被清空"的误触无法恢复。
        LoadMcpItems();

        var first = McpItems.FirstOrDefault(i => savedIds.Contains(i.Skill.Id));
        if (first != null) OnSelectMcp(first);

        LogService.Instance.AddLog("McpManager",
            $"已从 JSON 导入 {savedIds.Count} 个 MCP 服务器：{string.Join(", ", entries.Select(e => e.Name))}",
            "success");
    }

    private void OnSelectMcp(McpListItem item)
    {
        DeselectAll();
        item.IsSelected = true;
        _selectedMcp = item;
        LoadMcpEditor(item.Skill, item);
    }

    private async Task OnSaveMcpAsync()
    {
        // 同步回 McpServer 配置
        if (EditingMcp.McpServer == null)
            EditingMcp.McpServer = new McpServerConfig();

        EditingMcp.McpServer.Transport = IsStdioTransport ? "stdio" : "sse";

        // SSE 地址先校验，避免保存一个必然超时的端点
        McpUrlError = "";
        if (!IsStdioTransport)
        {
            var url = EditingMcp.McpServer.Url?.Trim() ?? "";
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                McpUrlError = "SSE 地址必须是 http/https 绝对地址（例如 http://127.0.0.1:8000/sse）";
                return;
            }
            EditingMcp.McpServer.Url = url;
        }

        EditingMcp.McpServer.Args = EditingMcpArgs
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToArray();

        try
        {
            EditingMcp.McpServer.Headers = string.IsNullOrWhiteSpace(EditingMcpHeadersJson) || EditingMcpHeadersJson == "{}"
                ? new Dictionary<string, string>()
                : JsonConvert.DeserializeObject<Dictionary<string, string>>(EditingMcpHeadersJson)
                  ?? new Dictionary<string, string>();
        }
        catch
        {
            HeadersJsonError = "Headers JSON 格式错误";
            return;
        }

        // 解析环境变量 JSON
        try
        {
            EditingMcp.McpServer.Env = string.IsNullOrWhiteSpace(EditingMcpEnvJson) || EditingMcpEnvJson == "{}"
                ? new Dictionary<string, string>()
                : JsonConvert.DeserializeObject<Dictionary<string, string>>(EditingMcpEnvJson)
                  ?? new Dictionary<string, string>();
        }
        catch
        {
            EnvJsonError = "JSON 格式错误，请检查";
            return;
        }

        _storage.SaveSkill(EditingMcp);



        LogService.Instance.AddLog("McpManager", $"MCP 配置已保存: {EditingMcp.Name}", "success");

        // 如果是已运行的服务器，询问是否重启
        if (_selectedMcp?.Status == McpServerStatus.Running)
        {
            var result = MessageBox.Show(
                "配置已保存。是否立即重启该 MCP 服务器以应用新配置？",
                "重启确认", MessageBoxButton.YesNo, MessageBoxImage.Question);

            if (result == MessageBoxResult.Yes)
                await RestartMcpAsync(_selectedMcp);
        }

        LoadMcpItems();
    }

    private async Task OnToggleMcpAsync(McpListItem item)
    {
        if (item.Status == McpServerStatus.Running)
            await StopMcpAsync(item);
        else
            await StartMcpAsync(item);
    }

    private async Task OnToggleEditingMcpAsync()
    {
        if (_selectedMcp == null) return;
        await OnToggleMcpAsync(_selectedMcp);
    }

    private async Task RestartMcpAsync(McpListItem item)
    {
        await StopMcpAsync(item);
        await Task.Delay(500);
        await StartMcpAsync(item);
    }

    private async Task OnReloadMcpToolsAsync()
    {
        if (_selectedMcp == null) return;
        await RestartMcpAsync(_selectedMcp);
    }

    private async Task OnDeleteMcpAsync(McpListItem item)
    {
        var r = MessageBox.Show($"确认删除 MCP 服务器「{item.Name}」？",
            "删除确认", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (r != MessageBoxResult.Yes) return;

        if (item.Status == McpServerStatus.Running)
            await StopMcpAsync(item);

        _storage.DeleteSkill(item.Skill.Id);
        McpItems.Remove(item);

        if (_selectedMcp == item)
        {
            _selectedMcp = null;
            IsEmptyState = true;
            IsMcpEditorVisible = false;
        }
    }

    private void OnBrowseExe()
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择可执行文件",
            Filter = "可执行文件|*.exe;*.cmd;*.bat|所有文件|*.*"
        };
        if (dialog.ShowDialog() == true && EditingMcp.McpServer != null)
            EditingMcp.McpServer.Command = dialog.FileName;
    }

    private void OnDetectCommand()
    {
        string cmd = EditingMcp.McpServer?.Command ?? "";
        if (string.IsNullOrEmpty(cmd))
        {
            CommandDetectResult = "❌ 请先填写命令";
            return;
        }

        // 用 ResolveCommand 查找
        string resolved = _mcpService.ResolveCommandPublic(cmd);
        if (File.Exists(resolved))
            CommandDetectResult = $"✅ 找到: {resolved}";
        else
            CommandDetectResult = $"❌ 未找到 [{cmd}]，请检查 Node.js 是否已安装或填写完整路径";

        RaisePropertyChanged(nameof(HasCommandDetectResult));
        RaisePropertyChanged(nameof(CommandDetectColor));
    }

    #endregion

    #region a2a

    private void LoadA2AItems()
    {
        string? selectedId = _selectedA2A?.Config.Id;

        A2AItems.Clear();
        foreach (var cfg in _storage.ConfigModel.A2AConfig.Agents)
        {
            A2AItems.Add(new A2AListItem { Config = cfg });
        }

        if (selectedId != null)
        {
            var toSelect = A2AItems.FirstOrDefault(i => i.Config.Id == selectedId);
            if (toSelect != null)
            {
                toSelect.IsSelected = true;
                _selectedA2A = toSelect;
            }
        }
    }

    private void OnAddA2A()
    {
        IsA2ATab = true;
        DeselectAll();

        _selectedA2A = null;
        EditingA2A = new A2AAgentConfig
        {
            Name = "新 A2A Agent",
            Url = "http://localhost:5000/",
            PreferredBinding = "auto",
            IsEnabled = true
        };
        A2AHeadersJson = "";
        A2ATestResult = "";
        A2AHeadersJsonError = "";

        IsA2AEditorVisible = true;
        IsEmptyState = false;
    }

    private void OnSelectA2A(A2AListItem item)
    {
        if (item == null) return;

        DeselectAll();
        item.IsSelected = true;
        _selectedA2A = item;

        EditingA2A = CloneA2A(item.Config);
        A2AHeadersJson = item.Config.Headers?.Count > 0
            ? JsonConvert.SerializeObject(item.Config.Headers, Formatting.Indented)
            : "";
        A2AHeadersJsonError = "";
        A2ATestResult = "";

        IsA2AEditorVisible = true;
        IsEmptyState = false;
    }

    private async Task OnSaveA2AAsync()
    {
        var draft = EditingA2A;

        if (string.IsNullOrWhiteSpace(draft.Name))
        {
            LogService.Instance.AddLog("A2A", "A2A 配置保存失败：名称不能为空。", "warning");
            return;
        }
        if (!Uri.TryCreate((draft.Url ?? "").Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            LogService.Instance.AddLog("A2A", "A2A 配置保存失败：地址必须是 http/https 绝对地址。", "warning");
            return;
        }
        if (HasA2AHeadersJsonError)
        {
            LogService.Instance.AddLog("A2A", "A2A 配置保存失败：Headers JSON 格式错误。", "warning");
            return;
        }

        try
        {
            draft.Headers = string.IsNullOrWhiteSpace(A2AHeadersJson) || A2AHeadersJson.Trim() == "{}"
                ? new Dictionary<string, string>()
                : JsonConvert.DeserializeObject<Dictionary<string, string>>(A2AHeadersJson)
                  ?? new Dictionary<string, string>();
        }
        catch
        {
            A2AHeadersJsonError = "Headers JSON 格式错误";
            return;
        }

        draft.Name = draft.Name.Trim();
        draft.Url = uri.AbsoluteUri;
        if (string.IsNullOrWhiteSpace(draft.PreferredBinding)) draft.PreferredBinding = "auto";

        var agents = _storage.ConfigModel.A2AConfig.Agents;
        var existing = agents.FirstOrDefault(a => a.Id == draft.Id);
        if (existing == null)
        {
            agents.Add(draft);
            existing = draft;
        }
        else
        {
            existing.Name = draft.Name;
            existing.Url = draft.Url;
            existing.Description = draft.Description;
            existing.Headers = draft.Headers;
            existing.PreferredBinding = draft.PreferredBinding;
            existing.IsEnabled = draft.IsEnabled;
        }

        _storage.SaveAppConfig("A2A");
        NotifyA2AChanged();

        _selectedA2A = null;
        LoadA2AItems();
        var selected = A2AItems.FirstOrDefault(i => i.Config.Id == existing.Id);
        if (selected != null)
        {
            OnSelectA2A(selected);
        }

        LogService.Instance.AddLog("A2A", $"A2A 配置已保存: {existing.Name}", "success");

        // 保存后立刻探测一次：界面上直接显示"是否真的连得上 + 远端能力"，不留假状态。
        await DiscoverAndUpdateAsync(existing);
    }

    private async Task OnTestA2AAsync()
    {
        if (IsA2ATesting) return;

        var draft = EditingA2A;

        if (!Uri.TryCreate((draft.Url ?? "").Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            A2ATestResult = "❌ 地址必须是 http/https 绝对地址";
            return;
        }
        if (HasA2AHeadersJsonError)
        {
            A2ATestResult = "❌ Headers JSON 格式错误";
            return;
        }

        // 用编辑框里的值（允许保存前试连），但不改配置对象本身。
        var probe = CloneA2A(draft);
        probe.Url = uri.AbsoluteUri;
        try
        {
            probe.Headers = string.IsNullOrWhiteSpace(A2AHeadersJson) || A2AHeadersJson.Trim() == "{}"
                ? new Dictionary<string, string>()
                : JsonConvert.DeserializeObject<Dictionary<string, string>>(A2AHeadersJson)
                  ?? new Dictionary<string, string>();
        }
        catch
        {
            A2AHeadersJsonError = "Headers JSON 格式错误";
            return;
        }

        await DiscoverAndUpdateAsync(probe);
    }

    private async Task DiscoverAndUpdateAsync(A2AAgentConfig entity)
    {
        var item = A2AItems.FirstOrDefault(i => i.Config.Id == entity.Id);
        A2ATestResult = "";
        IsA2ATesting = true;

        try
        {
            var info = await _a2aService.DiscoverAsync(entity);

            if (item != null)
            {
                item.StateText = "● 已连接";
                item.StateColor = "#A6E3A1";
            }

            string skills = info.Skills.Count > 0
                ? string.Join("、", info.Skills.Take(10))
                : "（未声明技能）";
            string text = $"✅ 已连接：{info.Name}"
                + (string.IsNullOrWhiteSpace(info.Version) ? "" : $"  v{info.Version}")
                + $"\n{Trim(info.Description, 300)}"
                + $"\n能力：{skills}"
                + (info.ProtocolBindings.Count > 0 ? $"\n协议：{string.Join(" / ", info.ProtocolBindings)}" : "")
                + (info.SecuritySchemes is { Count: > 0 }
                    ? $"\n鉴权：{string.Join(" / ", info.SecuritySchemes)}（请在请求头中提供凭据）" : "")
                + (info.Streaming ? "\n流式：支持" : "")
                + (info.PushNotifications ? "\n推送通知：支持" : "");

            A2ATestResult = text;
            LogService.Instance.AddLog("A2A",
                $"已连接远端 Agent「{info.Name}」（{entity.Url}），技能 {info.Skills.Count} 个", "success");
        }
        catch (Exception ex)
        {
            if (item != null)
            {
                item.StateText = "✗ 连接失败";
                item.StateColor = "#F38BA8";
            }
            A2ATestResult = $"❌ 连接失败：{ex.Message}";
            LogService.Instance.AddLog("A2A",
                $"连接失败「{entity.Name}」（{entity.Url}）：{ex.Message}", "error");
        }
        finally
        {
            IsA2ATesting = false;
        }
    }

    private void OnToggleA2A(A2AListItem item)
    {
        if (item == null) return;

        item.Config.IsEnabled = !item.Config.IsEnabled;
        item.RefreshEnabled();
        _storage.SaveAppConfig("A2A");
        NotifyA2AChanged();

        LogService.Instance.AddLog("A2A",
            $"{(item.Config.IsEnabled ? "启用" : "禁用")} A2A Agent: {item.Name}", "info");
    }

    private async Task OnDeleteA2AAsync(A2AListItem item)
    {
        if (item == null) return;

        var r = MessageBox.Show($"确认删除 A2A Agent「{item.Name}」？",
            "删除确认", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (r != MessageBoxResult.Yes) return;

        _storage.ConfigModel.A2AConfig.Agents.RemoveAll(a => a.Id == item.Config.Id);
        _storage.SaveAppConfig("A2A");
        NotifyA2AChanged();

        if (_selectedA2A == item)
        {
            _selectedA2A = null;
            EditingA2A = new A2AAgentConfig();
            A2AHeadersJson = "";
            A2ATestResult = "";
            IsA2AEditorVisible = false;
            IsEmptyState = true;
        }

        LoadA2AItems();
        LogService.Instance.AddLog("A2A", $"已删除 A2A Agent: {item.Name}", "success");
    }

    private void NotifyA2AChanged()
    {
        _a2aService.InvalidateCache();
        _ea.GetEvent<AgentToolsChangedEvent>().Publish();
    }

    private void ValidateA2AHeadersJson(string json)
    {
        A2AHeadersJsonError = "";
        if (string.IsNullOrWhiteSpace(json)) return;

        try
        {
            var obj = JObject.Parse(json);
            if (obj.Properties().Any(p => p.Value.Type is JTokenType.Object or JTokenType.Array))
                A2AHeadersJsonError = "Header 的值必须是字符串";
        }
        catch
        {
            A2AHeadersJsonError = "JSON 格式错误";
        }
    }

    private static A2AAgentConfig CloneA2A(A2AAgentConfig c) =>
        JsonConvert.DeserializeObject<A2AAgentConfig>(JsonConvert.SerializeObject(c)) ?? new();

    private static string Trim(string text, int max)
        => string.IsNullOrEmpty(text) ? "" : (text.Length <= max ? text : text[..max] + "…");

    #endregion

    #region skill
    private void OnAddSkill()
    {
        IsSkillTab = true;
        var newSkill = new SkillModel
        {
            Id = "skill_" + Guid.NewGuid().ToString("N")[..8],
            Name = "新技能",
            ImplementationType = "PYTHON",
            IsEnabled = true
        };

        DeselectAll();
        LoadSkillEditor(newSkill, null);
    }

    private void OnSelectSkill(SkillListItem item)
    {
        DeselectAll();
        item.IsSelected = true;
        _selectedSkill = item;
        LoadSkillEditor(item.Skill, item);
    }

    private void LoadSkillEditor(SkillModel skill, SkillListItem? item)
    {
        EditingSkill = CloneSkill(skill);
        IsFileReference = IsScriptFileName(skill.ImplementationScript);
        EditingToolDefJson = skill.ToolDefinition != null
            ? JsonConvert.SerializeObject(skill.ToolDefinition, Formatting.Indented)
            : "";
        SkillTestResult = "";

        IsMcpEditorVisible = false;
        IsSkillEditorVisible = true;
        IsEmptyState = false;

        RaisePropertyChanged(nameof(IsScriptSkill));
        RaisePropertyChanged(nameof(IsMarkdownSkill));
    }

    private void OnSaveSkill()
    {
        if (string.IsNullOrWhiteSpace(EditingSkill.Name))
        {
            MessageBox.Show("请填写技能名称", "提示", MessageBoxButton.OK);
            return;
        }

        // 解析 ToolDefinition JSON
        if (!string.IsNullOrWhiteSpace(EditingToolDefJson))
        {
            try
            {
                EditingSkill.ToolDefinition = JObject.Parse(EditingToolDefJson);
            }
            catch
            {
                ToolDefJsonError = "Tool Definition JSON 格式错误";
                return;
            }
        }
        else
        {
            EditingSkill.ToolDefinition = null;
        }

        EditingSkill.LastModifiedDate = DateTime.Now;
        _storage.SaveSkill(EditingSkill);


        LogService.Instance.AddLog("McpManager", $"技能已保存: {EditingSkill.Name}", "success");

        LoadSkillItems();
    }

    private void OnToggleSkillEnabled(SkillListItem item)
    {
        item.Skill.IsEnabled = item.IsEnabled;

        _storage.SaveSkill(item.Skill);

        // 2. ✅ 发送工具变更事件
        _ea.GetEvent<AgentToolsChangedEvent>().Publish();

        LogService.Instance.AddLog("McpManager",
            $"技能 [{item.Name}] {(item.IsEnabled ? "已启用" : "已禁用")}", "info");
    }

    private void OnDeleteSkill(SkillListItem item)
    {
        var r = MessageBox.Show($"确认删除技能「{item.Name}」？",
            "删除确认", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (r != MessageBoxResult.Yes) return;

        _storage.DeleteSkill(item.Skill.Id);
        SkillItems.Remove(item);



        if (_selectedSkill == item)
        {
            _selectedSkill = null;
            IsEmptyState = true;
            IsSkillEditorVisible = false;
        }
    }

    private async Task OnTestSkillAsync()
    {
        if (EditingSkill == null) return;

        SkillTestResult = "⏳ 正在运行...";
        RaisePropertyChanged(nameof(HasTestResult));

        try
        {
            string result = await _skillService.ExecuteDynamicSkillAsync(
                EditingSkill, "{}", _appContext, _storage);
            SkillTestResult = result;
        }
        catch (Exception ex)
        {
            SkillTestResult = $"❌ {ex.Message}";
        }

        RaisePropertyChanged(nameof(HasTestResult));
    }

    private void OnInputToolDef()
    {

        var jsontodef = $$"""
            {
              "type": "function",
              "function": {
                "name": "count_files_py",
                "description": "统计工作区文件",
                "parameters": {
                  "type": "object",
                  "properties": {
                    "category": {
                      "type": "string"
                    }
                  }
                }
              }
            }
            """;

        if (!string.IsNullOrWhiteSpace(EditingToolDefJson)) return;
        try
        {
            var obj = JToken.Parse(jsontodef);
            EditingToolDefJson = obj.ToString(Formatting.Indented);
        }
        catch { /* 格式错误时不操作 */ }
    }

    private void OnFormatToolDef()
    {
        if (string.IsNullOrWhiteSpace(EditingToolDefJson)) return;
        try
        {
            var obj = JToken.Parse(EditingToolDefJson);
            EditingToolDefJson = obj.ToString(Formatting.Indented);
        }
        catch { /* 格式错误时不操作 */ }
    }

    private void OnSelectScript()
    {
        string scriptsPath = Path.Combine(
            _storage.GetFolder("", "", FolderCategory.SkillTemplates),
            "Scripts");

        var dialog = new OpenFileDialog
        {
            InitialDirectory = scriptsPath,
            Filter = "All Files (*.*)|*.*",
            Multiselect = false
        };

        if (dialog.ShowDialog() == true)
        {
            // 只保存文件名
            EditingSkill.ImplementationScript = Path.GetFileName(dialog.FileName);

            // 如果你想保存完整路径：
            // EditingSkill.ImplementationScript = dialog.FileName;
        }
    }

    private void OnOpenScriptsFolder()
    {
        string path = Path.Combine(
            _storage.GetFolder("", "", FolderCategory.SkillTemplates), "Scripts");
        if (!Directory.Exists(path)) Directory.CreateDirectory(path);
        System.Diagnostics.Process.Start("explorer.exe", path);
    }

    // ── 工具方法
    private void DeselectAll()
    {
        foreach (var item in ModelItems) item.IsSelected = false;
        foreach (var item in McpItems) item.IsSelected = false;
        foreach (var item in A2AItems) item.IsSelected = false;
        foreach (var item in SkillItems) item.IsSelected = false;
        _selectedModel = null;
        _selectedMcp = null;
        _selectedA2A = null;
        _selectedSkill = null;

        IsModelEditorVisible = false;
        IsMcpEditorVisible = false;
        IsA2AEditorVisible = false;
        IsSkillEditorVisible = false;
        IsEmptyState = true;
    }


    private void UpdateEditorVisibility()
    {
        // 默认进入空状态
        IsModelEditorVisible = false;
        IsMcpEditorVisible = false;
        IsA2AEditorVisible = false;
        IsSkillEditorVisible = false;
        // AG-UI 内容全在左侧面板，右侧留空即可（不显示"左侧选择项目"提示）
        IsEmptyState = !IsAgUiTab;

        // 如果当前 Tab 已经有选中项，则恢复编辑器的显示
        if (IsModelTab && _selectedModel != null)
        {
            IsModelEditorVisible = true;
            IsEmptyState = false;
        }
        else if (IsMcpTab && _selectedMcp != null)
        {
            IsMcpEditorVisible = true;
            IsEmptyState = false;
        }
        else if (IsA2ATab && _selectedA2A != null)
        {
            IsA2AEditorVisible = true;
            IsEmptyState = false;
        }
        else if (IsSkillTab && _selectedSkill != null)
        {
            IsSkillEditorVisible = true;
            IsEmptyState = false;
        }
    }

    private static SkillModel CloneSkill(SkillModel s) =>
        JsonConvert.DeserializeObject<SkillModel>(JsonConvert.SerializeObject(s)) ?? new();

    private static bool IsScriptFileName(string? script)
    {
        if (string.IsNullOrEmpty(script)) return false;
        if (script.Contains('\n') || script.Contains('\r')) return false;
        string lower = script.ToLower();
        return lower.EndsWith(".py") || lower.EndsWith(".ps1") ||
               lower.EndsWith(".js") || lower.EndsWith(".bat") || lower.EndsWith(".cmd");
    }

    private void ValidateEnvJson(string json)
    {
        EnvJsonError = "";

        if (string.IsNullOrWhiteSpace(json))
        {
            RaisePropertyChanged(nameof(HasEnvJsonError));
            return;
        }

        try
        {
            var obj = JObject.Parse(json);

            foreach (var prop in obj.Properties())
            {
                if (string.IsNullOrWhiteSpace(prop.Name))
                {
                    EnvJsonError = "环境变量名称不能为空";
                    break;
                }

                if (prop.Value.Type is JTokenType.Object or JTokenType.Array)
                {
                    EnvJsonError = $"变量 {prop.Name} 的值只能是字符串、数字或布尔值";
                    break;
                }
            }
        }
        catch
        {
            EnvJsonError = "JSON 格式错误";
        }

        RaisePropertyChanged(nameof(HasEnvJsonError));
    }

    private void ValidateToolDefJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        { ToolDefJsonError = ""; RaisePropertyChanged(nameof(HasToolDefJsonError)); return; }
        try { JToken.Parse(json); ToolDefJsonError = ""; }
        catch { ToolDefJsonError = "JSON 格式错误"; }
        RaisePropertyChanged(nameof(HasToolDefJsonError));
    }

    #endregion

    #region HTTP 知识库直连

    private void LoadKbConfig()
    {
        var cfg = _storage.ConfigModel.KbHttp ?? new KbHttpConfig();
        KbBaseUrl = string.IsNullOrWhiteSpace(cfg.BaseUrl)
            ? "http://127.0.0.1:8010/api/v1/agent/kb" : cfg.BaseUrl;
        KbDelegation = cfg.DelegationToken;
        KbApiKey = cfg.ApiKeyToken;
        KbTimeoutText = cfg.TimeoutSeconds.ToString();
    }

    /// <summary>只记"已保存"，绝不把令牌写进日志。</summary>
    private void OnSaveKbConfig()
    {
        var cfg = _storage.ConfigModel.KbHttp ??= new KbHttpConfig();
        cfg.BaseUrl = KbBaseUrl?.Trim() ?? "";
        cfg.DelegationToken = KbDelegation?.Trim() ?? "";
        cfg.ApiKeyToken = KbApiKey?.Trim() ?? "";
        cfg.TimeoutSeconds = int.TryParse(KbTimeoutText, out var timeout) && timeout is > 0 and <= 120
            ? timeout : 90;
        KbTimeoutText = cfg.TimeoutSeconds.ToString();
        _storage.SaveAppConfig("HTTP知识库");
        KbStatus = "已保存。工具类：kb_http_capabilities / kb_http_search / kb_http_read / kb_http_verify / kb_http_current_version（无需 MCP，与 MCP 的 kb_* 不冲突）。";
        LogService.Instance.AddLog("KbHttp", "HTTP 知识库配置已保存", "success");
    }

    private async Task OnTestKbConnectionAsync()
    {
        KbStatus = "正在测试 /capabilities…";
        try
        {
            OnSaveKbConfig();
            var result = await Agent.Tools.KbHttpTools.kb_http_capabilities();
            // 工具侧已遮掉 dgt_/agt_ 令牌；这里再截短，避免把整份 capabilities 塞进状态栏。
            KbStatus = result.StartsWith("[tool-error]")
                ? result
                : "连接成功：" + (result.Length > 600 ? result[..600] + "…" : result);
        }
        catch (Exception ex)
        {
            KbStatus = $"[tool-error] 测试失败：{ex.Message}";
        }
    }

    #endregion

    #region AG-UI（独立 AgentHost 管理，2026-12-03）

    private const string AgentHostUrl = "http://127.0.0.1:5280";
    private static HttpClient? _agUiHttp;
    private static HttpClient AgUiHttp => _agUiHttp ??= new HttpClient { Timeout = TimeSpan.FromSeconds(5) };

    // 服务状态：unknown / running / stopped
    private string _agUiStatus = "检测中…";
    public string AgUiStatus { get => _agUiStatus; set => SetProperty(ref _agUiStatus, value); }

    private string _agUiStatusDetail = string.Empty;
    public string AgUiStatusDetail { get => _agUiStatusDetail; set => SetProperty(ref _agUiStatusDetail, value); }

    private bool _agUiIsRunning;
    public bool AgUiIsRunning { get => _agUiIsRunning; set => SetProperty(ref _agUiIsRunning, value); }

    public ObservableCollection<string> AgUiModels { get; } = new();
    public ObservableCollection<string> AgUiWorkspaces { get; } = new();

    private string? _agUiSelectedModel;
    public string? AgUiSelectedModel
    {
        get => _agUiSelectedModel;
        set { if (SetProperty(ref _agUiSelectedModel, value) && value != null) _ = SwitchAgUiModelAsync(value); }
    }

    private string? _agUiSelectedWorkspace;
    public string? AgUiSelectedWorkspace
    {
        get => _agUiSelectedWorkspace;
        set { if (SetProperty(ref _agUiSelectedWorkspace, value) && value != null) _ = SwitchAgUiWorkspaceAsync(value); }
    }

    private string _agUiNote = string.Empty;
    public string AgUiNote { get => _agUiNote; set => SetProperty(ref _agUiNote, value); }

    private bool _agUiBusy;
    public bool AgUiBusy { get => _agUiBusy; set => SetProperty(ref _agUiBusy, value); }

    public DelegateCommand RefreshAgUiCommand { get; private set; } = null!;
    public DelegateCommand StartAgUiCommand { get; private set; } = null!;
    public DelegateCommand StopAgUiCommand { get; private set; } = null!;
    public DelegateCommand OpenAgUiCommand { get; private set; } = null!;

    private void InitAgUiCommands()
    {
        RefreshAgUiCommand = new DelegateCommand(async () => await RefreshAgUiAsync());
        StartAgUiCommand = new DelegateCommand(OnStartAgUi);
        StopAgUiCommand = new DelegateCommand(OnStopAgUi);
        OpenAgUiCommand = new DelegateCommand(() =>
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(AgentHostUrl) { UseShellExecute = true }); }
            catch (Exception ex) { AgUiStatusDetail = $"打开浏览器失败：{ex.Message}"; }
        });
    }

    /// <summary>刷新服务状态 + 模型/工作区列表（不阻塞 UI）。</summary>
    private async Task RefreshAgUiAsync()
    {
        if (AgUiBusy) return;
        AgUiBusy = true;
        try
        {
            var health = await AgUiHttp.GetAsync(AgentHostUrl + "/healthz");
            if (!health.IsSuccessStatusCode) throw new Exception($"healthz 返回 {(int)health.StatusCode}");

            AgUiIsRunning = true;
            AgUiStatus = "运行中";
            AgUiStatusDetail = $"{AgentHostUrl}";

            var json = JObject.Parse(await AgUiHttp.GetStringAsync(AgentHostUrl + "/v1/agent-config"));
            AgUiNote = json["note"]?.ToString() ?? string.Empty;

            var models = json["models"]?.Select(t => t["name"]?.ToString()).Where(s => !string.IsNullOrEmpty(s)).Cast<string>().ToArray()
                         ?? Array.Empty<string>();
            var workspaces = json["workspaces"]?.Select(t => t.ToString()).ToArray() ?? Array.Empty<string>();

            // 用 _ 前缀的 backing field 更新，避免 setter 触发切换接口导致死循环
            _agUiSelectedModel = json["activeModel"]?.ToString();
            _agUiSelectedWorkspace = json["activeWorkspace"]?.ToString();
            RaisePropertyChanged(nameof(AgUiSelectedModel));
            RaisePropertyChanged(nameof(AgUiSelectedWorkspace));

            AgUiModels.Clear(); foreach (var m in models) AgUiModels.Add(m);
            AgUiWorkspaces.Clear(); foreach (var w in workspaces) AgUiWorkspaces.Add(w);
        }
        catch (Exception ex)
        {
            AgUiIsRunning = false;
            AgUiStatus = "未运行";
            AgUiStatusDetail = $"未检测到 {AgentHostUrl} 上的 AgentHost（{ex.Message}）";
        }
        finally { AgUiBusy = false; }
    }

    private async Task SwitchAgUiModelAsync(string name)
    {
        await PostAgUiConfigAsync("/v1/agent-config/model", name, "模型");
    }

    private async Task SwitchAgUiWorkspaceAsync(string name)
    {
        await PostAgUiConfigAsync("/v1/agent-config/workspace", name, "工作区");
    }

    private async Task PostAgUiConfigAsync(string path, string name, string what)
    {
        try
        {
            var resp = await AgUiHttp.PostAsync(AgentHostUrl + path,
                new StringContent(new JObject { ["name"] = name }.ToString(), System.Text.Encoding.UTF8, "application/json"));
            if (!resp.IsSuccessStatusCode)
                AgUiStatusDetail = $"切换{what}失败：{(int)resp.StatusCode} {await resp.Content.ReadAsStringAsync()}";
            else
            {
                var r = JObject.Parse(await resp.Content.ReadAsStringAsync());
                AgUiNote = r["note"]?.ToString() ?? AgUiNote;
                AgUiStatusDetail = $"已切换到{what}：{name}（新会话生效）";
            }
        }
        catch (Exception ex) { AgUiStatusDetail = $"切换{what}失败：{ex.Message}"; }
    }

    private void OnStartAgUi()
    {
        // AgentHost exe 在产品的 sibling 目录（同一构建输出）或 bin\Debug\<tfm>
        var exe = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "TestStudio.AgentHost.exe");
        if (!File.Exists(exe))
        {
            // 开发布局：src\TestStudio\bin\<cfg>\<tfm> → src\AgentHost\bin\<cfg>\<tfm>
            var dir = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
            var candidate = dir.Parent?.Parent?.Parent?.CreateSubdirectory("AgentHost")
                ?.CreateSubdirectory(dir.Parent!.Name)?.CreateSubdirectory(dir.Name);
            if (candidate != null && File.Exists(Path.Combine(candidate.FullName, "TestStudio.AgentHost.exe")))
                exe = Path.Combine(candidate.FullName, "TestStudio.AgentHost.exe");
        }
        if (!File.Exists(exe))
        {
            AgUiStatusDetail = $"找不到 TestStudio.AgentHost.exe（试过 {exe}）；请先编译 src/AgentHost";
            return;
        }
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe)
            {
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(exe)!,
            });
            AgUiStatusDetail = "已发起启动，2 秒后自动刷新…";
            _ = Task.Run(async () => { await Task.Delay(2000); await System.Windows.Application.Current.Dispatcher.InvokeAsync(RefreshAgUiAsync); });
        }
        catch (Exception ex) { AgUiStatusDetail = $"启动失败：{ex.Message}"; }
    }

    private void OnStopAgUi()
    {
        try
        {
            var procs = System.Diagnostics.Process.GetProcessesByName("TestStudio.AgentHost");
            foreach (var p in procs) p.Kill(entireProcessTree: true);
            AgUiStatusDetail = procs.Length > 0 ? $"已停止 {procs.Length} 个 AgentHost 进程" : "没有运行中的 AgentHost 进程";
            _ = Task.Run(async () => { await Task.Delay(1000); await System.Windows.Application.Current.Dispatcher.InvokeAsync(RefreshAgUiAsync); });
        }
        catch (Exception ex) { AgUiStatusDetail = $"停止失败：{ex.Message}"; }
    }

    #endregion

    #region dialog

    // 关闭请求事件
    public DialogCloseListener RequestClose { get; }

    // 是否允许关闭
    public bool CanCloseDialog() => true;

    // 弹窗打开时的逻辑
    public void OnDialogOpened(IDialogParameters parameters)
    {
        // AG-UI tab 是默认 tab 以外最常点的；提前拉一次状态，点开就是热的
        if (IsAgUiTab) _ = RefreshAgUiAsync();
    }

    // 弹窗关闭后的逻辑
    public void OnDialogClosed() { }

    // 取消
    private void OnCancel()
    {
        RequestClose.Invoke(ButtonResult.Cancel);
    }
    #endregion
}
