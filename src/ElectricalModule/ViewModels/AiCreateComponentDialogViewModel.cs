using Core.Interfaces;
using Core.Models;
using ElectricalModule.Services;
using System.Collections.ObjectModel;
using System.Text.Json;

namespace ElectricalModule.ViewModels;

public class AiCreateComponentDialogViewModel : BindableBase, IDialogAware
{
    private readonly IAgentFactory _agentFactory;

    private string _userPrompt = "西门子 V20 变频器 (0.75kW)，型号 6SL3210-5BB17-5UV1，1AC 230V 输入，三相输出，带使能正转控制端子和报警继电器。";
    public string UserPrompt
    {
        get => _userPrompt;
        set => SetProperty(ref _userPrompt, value);
    }

    private string _statusMessage = "输入元件描述后，点击「调用 AI 生成」";
    public string StatusMessage
    {
        get => _statusMessage;
        set => SetProperty(ref _statusMessage, value);
    }

    private string _statusColor = "#94A3B8";
    public string StatusColor
    {
        get => _statusColor;
        set => SetProperty(ref _statusColor, value);
    }

    // 预览数据
    private string _resultName = "-";
    public string ResultName { get => _resultName; set => SetProperty(ref _resultName, value); }

    private string _resultCategory = "-";
    public string ResultCategory { get => _resultCategory; set => SetProperty(ref _resultCategory, value); }

    private string _resultSize = "-";
    public string ResultSize { get => _resultSize; set => SetProperty(ref _resultSize, value); }

    public ObservableCollection<AttributeRow> ResultAttributes { get; } = new();
    public ObservableCollection<PortDef> ResultPorts { get; } = new();
    private ComponentTemplate? _generatedTemplate;
    public DelegateCommand<string> SelectPresetCommand { get; }
    public DelegateCommand GenerateCommand { get; }
    public DelegateCommand SaveToLibraryCommand { get; }
    public DelegateCommand CancelCommand { get; }

    public AiCreateComponentDialogViewModel(IAgentFactory agentFactory)
    {
        _agentFactory = agentFactory;

        SelectPresetCommand = new DelegateCommand<string>(p => { if (!string.IsNullOrEmpty(p)) UserPrompt = p; });
        GenerateCommand = new DelegateCommand(async () => await ExecuteGenerateAsync());
        SaveToLibraryCommand = new DelegateCommand(OnSaveToLibrary);
        CancelCommand = new DelegateCommand(() => RequestClose.Invoke(ButtonResult.Cancel));
    }

    private async Task ExecuteGenerateAsync()
    {
        if (string.IsNullOrWhiteSpace(UserPrompt)) return;

        StatusMessage = "AI 正在理解元器件技术规格并设计端子拓扑...";
        StatusColor = "#FACC15";

        var systemInstructions = await ElectricalService.BuildComponentnPromptAsync();

        try
        {
            var agent = _agentFactory.CreateGeneralAgent("ComponentGenerator", systemInstructions);
            var raw = await agent.SendAsync(UserPrompt);
            var cleanJson = ExtractJsonObject(raw);

            if (string.IsNullOrEmpty(cleanJson))
            {
                StatusMessage = "生成失败：返回内容非合法 JSON";
                StatusColor = "#EF4444";
                return;
            }

            var dto = JsonSerializer.Deserialize<ImportedComponentDto>(cleanJson, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });

            if (dto == null || string.IsNullOrWhiteSpace(dto.Name) || dto.Ports == null || dto.Ports.Count == 0)
            {
                StatusMessage = "生成失败：解析后缺少名称或端口";
                StatusColor = "#EF4444";
                return;
            }

            // 更新预览界面
            ResultName = dto.Name;
            ResultCategory = dto.Category ?? "自定义";
            ResultSize = $"{dto.Width ?? 120} × {dto.Height ?? 80}";

            ResultAttributes.Clear();
            if (dto.Attributes != null)
            {
                foreach (var kv in dto.Attributes)
                    ResultAttributes.Add(new AttributeRow { Key = kv.Key, Value = kv.Value });
            }

            ResultPorts.Clear();
            foreach (var p in dto.Ports)
            {
                ResultPorts.Add(new PortDef { Id = p.Id, Group = p.Group });
            }

            // 构建最终模板
            _generatedTemplate = new ComponentTemplate
            {
                Name = dto.Name,
                Category = dto.Category ?? "自定义",
                Width = dto.Width ?? 120,
                Height = dto.Height ?? 80,
                Color = dto.Color ?? "#3B82F6",
                SvgMarkup = "", // 通用矩形渲染
                Ports = ResultPorts.ToList(),
                Attributes = dto.Attributes ?? new Dictionary<string, string>(),
                IsBuiltIn = false
            };

            StatusMessage = $"✔ 生成成功！识别出 {dto.Ports.Count} 个端子，{ResultAttributes.Count} 项规格参数";
            StatusColor = "#22C55E";
        }
        catch (Exception ex)
        {
            StatusMessage = $"生成异常: {ex.Message}";
            StatusColor = "#EF4444";
        }
    }

    private void OnSaveToLibrary()
    {
        if (_generatedTemplate == null)
        {
            StatusMessage = "请先点击「调用 AI 生成」成功后再保存！";
            StatusColor = "#EF4444";
            return;
        }

        var parameters = new DialogParameters { { "Template", _generatedTemplate } };
        RequestClose.Invoke(parameters, ButtonResult.OK);
    }

    private static string? ExtractJsonObject(string raw)
    {
        int start = raw.IndexOf('{');
        int end = raw.LastIndexOf('}');
        if (start < 0 || end < 0 || end <= start) return null;
        return raw[start..(end + 1)];
    }

    public string Title => "AI 智能创建电气元件";
    public DialogCloseListener RequestClose { get; }
    public bool CanCloseDialog() => true;
    public void OnDialogOpened(IDialogParameters parameters) { }
    public void OnDialogClosed() { }
}