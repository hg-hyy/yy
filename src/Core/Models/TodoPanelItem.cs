namespace Core.Models;

/// <summary>
/// 只读待办面板的一行（**展示模型**，不是持久化模型）。
///
/// 持久化用的是 <c>Core.Services.TodoItem</c>；这里单独建一个，是为了把
/// 「状态 → 记号 / 颜色」的判定放在 UI 数据侧，XAML 只做绑定，不写转换器逻辑。
/// 状态字符串与 <c>TodoStatus</c> 三态一致（由 TodoPanelContractTests 静态守着，
/// 避免两边漂移）；刻意不用 Shared 的类型，防止 Core → Shared 的反向依赖。
/// </summary>
public sealed class TodoPanelItem
{
    public string Content { get; init; } = "";
    public string Status { get; init; } = "";

    public string Mark => Status switch
    {
        "completed" => "[x]",
        "in_progress" => "[~]",
        _ => "[ ]",
    };

    public bool IsDone => Status == "completed";
    public bool IsDoing => Status == "in_progress";
}
