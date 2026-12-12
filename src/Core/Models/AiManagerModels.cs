using Core.Enums;
using System;
using System.Collections.Generic;
using System.Text;

namespace Core.Models;

public class ModelListItem : BindableBase
{
    public AiModel Ai { get; set; } = null!;

    // 增加配置名称属性
    private string _configName = string.Empty;
    public string ConfigName
    {
        get => _configName;
        set => SetProperty(ref _configName, value);
    }

    private bool _isSelected;
    public bool IsSelected { get => _isSelected; set => SetProperty(ref _isSelected, value); }

    private bool _isEnabled;
    public bool IsEnabled
    {
        get => _isEnabled;
        set => SetProperty(ref _isEnabled, value);
    }

    public string Name => Ai.Model;
    public string ApiKey => Ai.ApiKey;
    public string Endpoint => Ai.Endpoint;

}

public class McpListItem : BindableBase
{
    public SkillModel Skill { get; set; } = null!;

    private McpServerStatus _status = McpServerStatus.Stopped;
    public McpServerStatus Status
    {
        get => _status;
        set
        {
            SetProperty(ref _status, value);
            RaisePropertyChanged(nameof(StatusText));
            RaisePropertyChanged(nameof(ToggleIcon));
            RaisePropertyChanged(nameof(ToggleTooltip));
        }
    }

    private bool _isSelected;
    public bool IsSelected { get => _isSelected; set => SetProperty(ref _isSelected, value); }

    // ★ 2026-11-28：启动失败原因直接在列表里可见，不再只写日志
    private string _errorMessage = "";
    public string ErrorMessage
    {
        get => _errorMessage;
        set { SetProperty(ref _errorMessage, value); RaisePropertyChanged(nameof(HasError)); }
    }
    public bool HasError => !string.IsNullOrEmpty(_errorMessage);

    public string Name => Skill.Name;
    public string Description => Skill.Description ?? "";

    public string StatusText => Status switch
    {
        McpServerStatus.Running => "● 运行中",
        McpServerStatus.Starting => "◌ 启动中...",
        McpServerStatus.Error => "✗ 错误",
        _ => "○ 已停止"
    };

    public string ToggleIcon => Status == McpServerStatus.Running ? "\uead7" : "\uead3";
    public string ToggleTooltip => Status == McpServerStatus.Running ? "停止" : "启动";
}

/// <summary>AI 配置界面里的 A2A 端点列表项。</summary>
public class A2AListItem : BindableBase
{
    public A2AAgentConfig Config { get; set; } = null!;

    private bool _isSelected;
    public bool IsSelected { get => _isSelected; set => SetProperty(ref _isSelected, value); }

    private string _stateText = "○ 未检测";
    public string StateText
    {
        get => _stateText;
        set => SetProperty(ref _stateText, value);
    }

    private string _stateColor = "#6C7086";
    public string StateColor
    {
        get => _stateColor;
        set => SetProperty(ref _stateColor, value);
    }

    public string Name => string.IsNullOrWhiteSpace(Config.Name) ? Config.Url : Config.Name;
    public string Url => Config.Url;
    public bool IsEnabled => Config.IsEnabled;
    public string ToggleIcon => Config.IsEnabled ? "\uead7" : "\uead3";
    public string ToggleTooltip => Config.IsEnabled ? "禁用" : "启用";

    public void RefreshEnabled()
    {
        RaisePropertyChanged(nameof(IsEnabled));
        RaisePropertyChanged(nameof(ToggleIcon));
        RaisePropertyChanged(nameof(ToggleTooltip));
    }
}

public class SkillListItem : BindableBase
{
    public SkillModel Skill { get; set; } = null!;

    private bool _isSelected;
    public bool IsSelected { get => _isSelected; set => SetProperty(ref _isSelected, value); }

    private bool _isEnabled;
    public bool IsEnabled
    {
        get => _isEnabled;
        set => SetProperty(ref _isEnabled, value);
    }

    public string Id => Skill.Id;
    public string Name => Skill.Name;
    public string Description => Skill.Description ?? "";
    public string ImplementationType => Skill.ImplementationType ?? "";
    public string Icon => Skill.Icon ?? "📄";
}

