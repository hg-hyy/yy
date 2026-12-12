namespace Core.Models;

public class CommandModel
{
    /// <summary>
    /// 显示的主标题内容 (例如: "Generate: Test Plan")
    /// </summary>
    public string Label { get; set; }

    /// <summary>
    /// 图标编码 (使用 Codicon 字体)
    /// </summary>
    public string Icon { get; set; }

    /// <summary>
    /// 右侧显示的快捷键提示 (例如: "Ctrl+Shift+P")
    /// </summary>
    public string Shortcut { get; set; }

    /// <summary>
    /// 所属分组名称 (用于逻辑分类)
    /// </summary>
    public string Group { get; set; }

    /// <summary>
    /// 选中该项后要执行的具体委托动作
    /// </summary>
    public Action ExecuteAction { get; set; }

    /// <summary>
    /// 构造函数
    /// </summary>
    public CommandModel(string label, Action action, string icon = null, string shortcut = null, string group = "General")
    {
        Label = label;
        ExecuteAction = action;
        Icon = icon;
        Shortcut = shortcut;
        Group = group;
    }
}

