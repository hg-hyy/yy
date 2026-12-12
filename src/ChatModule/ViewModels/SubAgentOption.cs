using Core.Models;

namespace ChatModule.ViewModels;

/// <summary>
/// ★ 2026-11-04：工具面板里的一行子 Agent（勾选 = 允许主 Agent 把活派给它）。
/// 内容全部来自 <c>AgentRegistry</c> 解析出的定义，界面不自己编描述：
/// 「界面上写的职责」与「注入提示词的委派目录」必须是同一份文字，否则用户按界面派活、模型按目录派活。
/// </summary>
public sealed class SubAgentOption : BindableBase
{
    private bool _isEnabled = true;

    public required string Key { get; init; }

    /// <summary>frontmatter 里的显示名（如「测试执行员」）。</summary>
    public required string DisplayName { get; init; }

    /// <summary>委派依据：这个 Agent 该在什么时候被派出去。</summary>
    public required string Description { get; init; }

    /// <summary>工具集摘要（悬停看全量，与目录里那份同源）。</summary>
    public required string ToolsText { get; init; }

    /// <summary>shell 归属 —— 用户最该关心的一列：它会不会在本机跑命令。</summary>
    public required string ShellText { get; init; }

    /// <summary>定义来自工作区覆盖还是发行库（决定删掉本地文件后会不会回落到内置）。</summary>
    public required string OriginText { get; init; }

    public bool IsEnabled
    {
        get => _isEnabled;
        set => SetProperty(ref _isEnabled, value);
    }

    /// <summary>映射成界面行；<paramref name="disabled"/> 里出现的 key 默认不勾选。</summary>
    public static SubAgentOption From(AgentDescriptor d, IEnumerable<string> disabled)
    {
        var off = disabled.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return new SubAgentOption
        {
            Key = d.Key,
            DisplayName = d.Name,
            Description = d.Description,
            ToolsText = d.Tools.Count == 0 ? "无工具" : string.Join(", ", d.Tools),
            ShellText = d.Shell == AgentShellMode.Persistent ? "共享父的持久 shell" : "不开 shell",
            OriginText = d.Origin switch
            {
                AgentOrigin.Overlay when d.ShadowsRelease => "工作区（覆盖内置）",
                AgentOrigin.Overlay => "工作区",
                _ => "内置",
            },
            IsEnabled = !off.Contains(d.Key),
        };
    }
}
