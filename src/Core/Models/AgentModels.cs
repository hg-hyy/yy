using Core.Enums;
using System.Collections.ObjectModel;


namespace Core.Models;

public class SessionHeader : BindableBase
{
    public string SessionId { get; set; }

    private string _displayName;
    public string DisplayName
    {
        get => _displayName;
        set => SetProperty(ref _displayName, value);
    }

    public string SessionStateJson { get; set; }

    public string SessionDbKey { get; set; }
    public DateTime LastUpdateTime { get; set; }

    private bool _isActive;
    public bool IsActive { get => _isActive; set => SetProperty(ref _isActive, value); }

    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

public enum ToolApprovalMode
{
    Default,        // 默认
    Auto,           // 自动
}



public class SessionModel
{
    public string Name { get; set; }
}

/// <summary>
/// ★ 2026-10-20:用户消息队列项.Agent 正在处理上一轮时,新输入排队等待,
/// 在聊天区顶部展示(可编辑/删除),当前轮结束后按顺序自动发送.
/// </summary>
public class QueuedMessage : BindableBase
{
    public QueuedMessage() : this(null) { }

    /// <summary>
    /// ★ 2026-12-02：从落盘恢复时**必须沿用原来的 id**。
    /// <para>队列改成按 id 增量落盘（<c>PendingQueueStore.Sync</c>）之后，id 就是条目身份：
    /// 恢复时重新生成 id，会让"同一条消息"在文件里变成两条（新的加上去、旧的被当成已删），
    /// 每切一次会话队列就翻倍。</para>
    /// </summary>
    public QueuedMessage(string? id)
        => Id = string.IsNullOrWhiteSpace(id) ? Guid.NewGuid().ToString("N") : id;

    public string Id { get; }

    private string _text = "";
    public string Text
    {
        get => _text;
        set => SetProperty(ref _text, value);
    }

    public DateTime CreatedAt { get; } = DateTime.Now;

    /// <summary>
    /// ★ 2026-11-16:这条队列项是**系统替 agent 排的**(后台任务完成通知),不是用户打的字.
    /// 用途只有一个:发送时不要给它画一个用户气泡——否则界面上会出现
    /// "我明明没说过这句话"的一行,而它其实是系统提示.
    /// </summary>
    public bool IsNotice { get; set; }

    /// <summary>单行预览(换行折叠成空格,过长截断).</summary>
    public string Preview
    {
        get
        {
            var t = (Text ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
            return t.Length > 120 ? t[..120] + "…" : t;
        }
    }
}

public class ApprovalModel : BindableBase
{
    public string Name { get; set; }
    public string Description { get; set; }

    public ToolApprovalMode ApprovalMode { get; set; }

    /// <summary>是否为当前选中的审批模式(列表项高亮用).</summary>
    private bool _isSelectedApproval;
    public bool IsSelectedApproval
    {
        get => _isSelectedApproval;
        set => SetProperty(ref _isSelectedApproval, value);
    }
}


public class SessionGroup : BindableBase
{
    public string GroupName { get; set; }

    private bool _isExpanded = true;
    public bool IsExpanded
    {
        get => _isExpanded;
        set => SetProperty(ref _isExpanded, value);
    }

    // 组内的会话集合
    public ObservableCollection<SessionHeader> Sessions { get; } = new();
}


// 工具项
public class ToolOption : BindableBase
{
    public string Name { get; set; }
    public string DisplayName { get; set; }
    public string Description { get; set; }

    private bool _isVisible = true;
    public bool IsVisible
    {
        get => _isVisible;
        set => SetProperty(ref _isVisible, value);
    }

    private bool _isEnabled = false;
    public bool IsEnabled
    {
        get => _isEnabled;
        set => SetProperty(ref _isEnabled, value);
    }

    private bool _isLocked;
    public bool IsLocked
    {
        get => _isLocked;
        set
        {
            if (SetProperty(ref _isLocked, value))
            {
                // 当 IsLocked 变化时,通知 UI 刷新与之关联的“可编辑”状态
                RaisePropertyChanged(nameof(CanEdit));
            }
        }
    }

    // 如果锁定了,就不能编辑 (CanEdit = false)
    public bool CanEdit => !IsLocked;
}

// 分类项
public class ToolCategoryModel : BindableBase
{
    public string CategoryName { get; set; }
    public ObservableCollection<ToolOption> Tools { get; } = new();

    public int TotalCount => Tools.Count;

    public int SelectedCount => Tools.Count(t => t.IsEnabled);

    private bool _isExpanded = true;
    public bool IsExpanded
    {
        get => _isExpanded;
        set => SetProperty(ref _isExpanded, value);
    }

    private bool _isVisible = true;
    public bool IsVisible
    {
        get => _isVisible;
        set => SetProperty(ref _isVisible, value);
    }

    private bool? _isAllSelected = false;
    public bool? IsAllSelected
    {
        get => _isAllSelected;
        set
        {
            if (SetProperty(ref _isAllSelected, value) && value.HasValue)
            {
                // 当用户手动勾选分类时,同步所有子项
                foreach (var tool in Tools)
                {

                    // ✅ 关键修复:只有未被锁定的工具才允许跟随全选逻辑改变状态
                    if (!tool.IsLocked)
                    {
                        tool.IsEnabled = value.Value;
                    }
                }
                UpdateStatus(); // 确保计数同步更新
            }
        }
    }

    public void UpdateStatus()
    {
        // ✅ 关键修复:只针对“未锁定”的工具进行统计判断
        var operableTools = Tools.Where(t => !t.IsLocked).ToList();

        // 如果该分类下全是核心工具(比如“系统内置”分类),默认它就是全选状态
        if (!operableTools.Any())
        {
            _isAllSelected = true;
        }
        else
        {
            if (operableTools.All(t => t.IsEnabled))
                _isAllSelected = true;
            else if (operableTools.All(t => !t.IsEnabled))
                _isAllSelected = false;
            else
                _isAllSelected = null; // 部分选中
        }

        // 触发 UI 刷新
        RaisePropertyChanged(nameof(IsAllSelected));
        RaisePropertyChanged(nameof(SelectedCount));
        RaisePropertyChanged(nameof(TotalCount));
    }

    // 搜索过滤
    public void ApplyFilter(string searchText)
    {
        if (string.IsNullOrWhiteSpace(searchText))
        {
            foreach (var t in Tools) t.IsVisible = true;
            IsVisible = true;
            return;
        }

        bool hasMatch = false;
        foreach (var t in Tools)
        {
            // 匹配名称或描述
            t.IsVisible = t.DisplayName.Contains(searchText, StringComparison.OrdinalIgnoreCase) ||
                          (t.Description?.Contains(searchText, StringComparison.OrdinalIgnoreCase) ?? false);
            if (t.IsVisible) hasMatch = true;
        }

        // 如果分类下有匹配的工具,则分类可见,并自动展开
        IsVisible = hasMatch;
        if (hasMatch) IsExpanded = true;
    }
}



public class BridgeCommand
{
    public BridgeCommandType Type { get; init; }
    public string? Payload { get; init; }  // 自由文本,测试 Agent 感知
    public DateTime IssuedAt { get; init; } = DateTime.Now;
}

public class StepSnapshot
{
    public int StepNumber { get; init; }
    public string StepAction { get; init; } = "";
    public string ExpectedResult { get; init; } = "";
    public DateTime WaitingAt { get; init; }
}

public class BridgeDecision
{
    public bool ShouldSkip { get; set; }
    public string SkipReason { get; set; } = "";
    public bool ShouldRedirect { get; set; }
    public string RedirectPayload { get; set; } = "";
    public bool ShouldAbort { get; set; }
    public bool ShouldAbortAll { get; set; }   // ← 新增:中止所有用例
    public string AbortReason { get; set; } = "";

    public bool HasPlanUpdate { get; set; }
    public string PlanUpdateJson { get; set; } = "";
}


public class TestPreferencesModel
{
    public string Framework { get; set; } = "pytest";
    public string Language { get; set; } = "Python";
    public string AssertStyle { get; set; } = "assert";
    public string? NamingConvention { get; set; }
}

public class AutomationPreferencesModel
{
    public string TargetTool { get; set; } = "Playwright";
    public string Language { get; set; } = "C#";
    public string DesignPattern { get; set; } = "PageObjectModel";
    public string LocatorStrategy { get; set; } = "TextAndCss";
    public string DocumentTone { get; set; } = "Professional";
    public string DefectManagement { get; set; } = "ZenTao";
}


// 包含 AI 评价的草稿包
public class TestPackage
{
    public string TaskType { get; set; }
    public string Content { get; set; }
    public AIReviewResult AuditReport { get; set; } = new AIReviewResult();
    public int AttemptCount { get; set; } = 0;    // 当前是第几次尝试
    public string Requirement { get; set; }       // 原始需求,审计时需要对比
    public int Version { get; set; } = 1;
}

// AI 审计结果
public class AIReviewResult
{
    public bool Passed { get; set; } // AI 是否建议通过
    public string Score { get; set; } // 评分
    public string Suggestions { get; set; } // 改进建议
    public List<string> MissingSections { get; set; } // 缺失章节
}

// 包装类:人工审核的结果及其对应的原始数据
public class HumanReviewResult
{
    public TestPackage Package { get; set; }
    public HumanDecision Decision { get; set; }
}

// 人类反馈
public class HumanDecision
{
    public bool Approved { get; set; }
    public string Feedback { get; set; }

    /// <summary>
    /// 这次决定是谁做的:human / timeout / auto / blocked(见 <see cref="PlanApprovalPolicy"/>).
    /// <para>★ 2026-11-18(无人值守):只有 Approved 这一个布尔值时,"人点的通过"与
    /// "没人回答所以按当前稿放行"长得一模一样——下游只能一律当成已评审.
    /// 这个字段是让两者可区分的唯一依据,缺省 human 表示"没特别说明就按人工算".</para>
    /// </summary>
    public string ApprovalSource { get; set; } = "human";

    // 【新增】携带之前的数据包,确保上下文不丢失
    public TestPackage PriorPackage { get; set; }
}
