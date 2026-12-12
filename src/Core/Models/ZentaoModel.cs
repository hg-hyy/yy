namespace Core.Models;

using Core.Helpers;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;
using Prism.Mvvm;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.Serialization;


// 1. 需求类型
[JsonConverter(typeof(StringEnumConverter))]
public enum StoryCategory
{
    [Description("功能"), EnumMember(Value = "feature")] Feature,
    [Description("接口"), EnumMember(Value = "interface")] Interface,
    [Description("性能"), EnumMember(Value = "performance")] Performance,
    [Description("安全"), EnumMember(Value = "safe")] Safe,
    [Description("体验"), EnumMember(Value = "experience")] Experience,
    [Description("改进"), EnumMember(Value = "improve")] Improve,
    [Description("其他"), EnumMember(Value = "other")] Other
}

// 2. 需求阶段
[JsonConverter(typeof(StringEnumConverter))]
public enum StoryStage
{
    [Description("未开始"), EnumMember(Value = "wait")] Wait,
    [Description("已计划"), EnumMember(Value = "planned")] Planned,
    [Description("已立项"), EnumMember(Value = "projected")] Projected,
    [Description("研发中"), EnumMember(Value = "developing")] Developing,
    [Description("研发完毕"), EnumMember(Value = "developed")] Developed,
    [Description("测试中"), EnumMember(Value = "testing")] Testing,
    [Description("测试完毕"), EnumMember(Value = "tested")] Tested,
    [Description("已验收"), EnumMember(Value = "verified")] Verified,
    [Description("已发布"), EnumMember(Value = "released")] Released,
    [Description("已关闭"), EnumMember(Value = "closed")] Closed
}

// 3. 需求来源
[JsonConverter(typeof(StringEnumConverter))]
public enum StorySource
{
    [Description("客户"), EnumMember(Value = "customer")] Customer,
    [Description("用户"), EnumMember(Value = "user")] User,
    [Description("产品经理"), EnumMember(Value = "po")] PO,
    [Description("市场"), EnumMember(Value = "market")] Market
}

// 4. 需求状态
[JsonConverter(typeof(StringEnumConverter))]
public enum StoryStatus
{
    [Description("草稿"), EnumMember(Value = "draft")] Draft,
    [Description("评审中"), EnumMember(Value = "reviewing")] Reviewing,
    [Description("激活"), EnumMember(Value = "active")] Active,
    [Description("已关闭"), EnumMember(Value = "closed")] Closed,
    // 禅道 20.8 与 22.x 实际返回的都是 changing（变更中），不是 changed
    [Description("变更中"), EnumMember(Value = "changing")] Changing
}

public class ZenDaoUser : BindableBase
{
    private int _id;
    public int Id
    {
        get => _id;
        set => SetProperty(ref _id, value);
    }

    private int _dept;
    public int Dept
    {
        get => _dept;
        set => SetProperty(ref _dept, value);
    }

    private string _role;
    public string Role
    {
        get => _role;
        set => SetProperty(ref _role, value);
    }

    private string _account;
    public string Account
    {
        get => _account;
        set => SetProperty(ref _account, value);
    }

    private string _avatar;
    public string Avatar
    {
        get => _avatar;
        set => SetProperty(ref _avatar, value);
    }

    private string _realname;
    public string Realname
    {
        get => _realname;
        set => SetProperty(ref _realname, value);
    }
}

public class ZenDaoProduct : BindableBase
{
    private int _id;
    public int Id
    {
        get => _id;
        set => SetProperty(ref _id, value);
    }


    private int _program;
    public int Program
    {
        get => _program;
        set => SetProperty(ref _program, value);
    }

    private string _name;
    public string Name
    {
        get => _name;
        set => SetProperty(ref _name, value);
    }

    private string _code;
    public string Code
    {
        get => _code;
        set => SetProperty(ref _code, value);
    }

    private string _bind;
    public string Bind
    {
        get => _bind;
        set => SetProperty(ref _bind, value);
    }

    private int _line;
    public int Line
    {
        get => _line;
        set => SetProperty(ref _line, value);
    }

    private string _type;
    public string Type
    {
        get => _type;
        set => SetProperty(ref _type, value);
    }

    private string _status;
    public string Status
    {
        get => _status;
        set => SetProperty(ref _status, value);
    }

    private string _subStatus;
    public string SubStatus
    {
        get => _subStatus;
        set => SetProperty(ref _subStatus, value);
    }

    private string _desc;
    public string Desc
    {
        get => _desc;
        set => SetProperty(ref _desc, value);
    }

    private string _acl;
    public string Acl
    {
        get => _acl;
        set => SetProperty(ref _acl, value);
    }

    private string _reviewer;
    public string Reviewer
    {
        get => _reviewer;
        set => SetProperty(ref _reviewer, value);
    }

    private string _deleted;
    public string Deleted
    {
        get => _deleted;
        set => SetProperty(ref _deleted, value);
    }

    private string _lineName;
    public string LineName
    {
        get => _lineName;
        set => SetProperty(ref _lineName, value);
    }

    private string _programName;
    public string ProgramName
    {
        get => _programName;
        set => SetProperty(ref _programName, value);
    }

    private DateTime? _createdDate;
    public DateTime? CreatedDate
    {
        get => _createdDate;
        set => SetProperty(ref _createdDate, value);
    }

    private string _createdVersion;
    public string CreatedVersion
    {
        get => _createdVersion;
        set => SetProperty(ref _createdVersion, value);
    }

    private int _order;
    public int Order
    {
        get => _order;
        set => SetProperty(ref _order, value);
    }

    #region 用户

    private ZenDaoUser _po;
    public ZenDaoUser PO
    {
        get => _po;
        set => SetProperty(ref _po, value);
    }

    private ZenDaoUser _qd;
    public ZenDaoUser QD
    {
        get => _qd;
        set => SetProperty(ref _qd, value);
    }

    private ZenDaoUser _rd;
    public ZenDaoUser RD
    {
        get => _rd;
        set => SetProperty(ref _rd, value);
    }

    private ZenDaoUser _createdBy;
    public ZenDaoUser CreatedBy
    {
        get => _createdBy;
        set => SetProperty(ref _createdBy, value);
    }

    #endregion

    #region 白名单

    private List<ZenDaoUser> _whitelist = new();
    public List<ZenDaoUser> Whitelist
    {
        get => _whitelist;

        set => SetProperty(ref _whitelist, value);
    }

    #endregion

    #region 统计信息

    private Dictionary<string, object> _stories = new();
    public Dictionary<string, object> Stories
    {
        get => _stories;
        set => SetProperty(ref _stories, value);
    }

    private Dictionary<string, object> _requirements = new();
    public Dictionary<string, object> Requirements
    {
        get => _requirements;
        set => SetProperty(ref _requirements, value);
    }

    private int _plans;
    public int Plans
    {
        get => _plans;
        set => SetProperty(ref _plans, value);
    }

    private int _releases;
    public int Releases
    {
        get => _releases;
        set => SetProperty(ref _releases, value);
    }

    private int _bugs;
    public int Bugs
    {
        get => _bugs;
        set => SetProperty(ref _bugs, value);
    }

    private int _unResolved;
    public int UnResolved
    {
        get => _unResolved;
        set => SetProperty(ref _unResolved, value);
    }

    private int _closedBugs;
    public int ClosedBugs
    {
        get => _closedBugs;
        set => SetProperty(ref _closedBugs, value);
    }

    private int _fixedBugs;
    public int FixedBugs
    {
        get => _fixedBugs;
        set => SetProperty(ref _fixedBugs, value);
    }

    private int _thisWeekBugs;
    public int ThisWeekBugs
    {
        get => _thisWeekBugs;
        set => SetProperty(ref _thisWeekBugs, value);
    }

    private int _assignToNull;
    public int AssignToNull
    {
        get => _assignToNull;
        set => SetProperty(ref _assignToNull, value);
    }

    private int _progress;
    public int Progress
    {
        get => _progress;
        set => SetProperty(ref _progress, value);
    }

    #endregion

    #region UI扩展属性

    public string StatusText =>
        Status switch
        {
            "normal" => "正常",
            "closed" => "已关闭",
            _ => Status
        };

    public string TypeText =>
        Type switch
        {
            "normal" => "普通产品",
            "branch" => "多分支产品",
            _ => Type
        };

    #endregion
}

public class ZenDaoBug : BindableBase
{
    private int _id;
    public int Id
    {
        get => _id;
        set => SetProperty(ref _id, value);
    }

    private int _project;
    public int Project
    {
        get => _project;
        set => SetProperty(ref _project, value);
    }

    private int _product;
    public int Product
    {
        get => _product;
        set => SetProperty(ref _product, value);
    }

    private int _branch;
    public int Branch
    {
        get => _branch;
        set => SetProperty(ref _branch, value);
    }

    private int _module;
    public int Module
    {
        get => _module;
        set => SetProperty(ref _module, value);
    }

    private int _execution;
    public int Execution
    {
        get => _execution;
        set => SetProperty(ref _execution, value);
    }

    private int _plan;
    public int Plan
    {
        get => _plan;
        set => SetProperty(ref _plan, value);
    }

    private int _story;
    public int Story
    {
        get => _story;
        set => SetProperty(ref _story, value);
    }

    private int _storyVersion;
    public int StoryVersion
    {
        get => _storyVersion;
        set => SetProperty(ref _storyVersion, value);
    }

    private int _task;
    public int Task
    {
        get => _task;
        set => SetProperty(ref _task, value);
    }

    private string _title;
    public string Title
    {
        get => _title;
        set => SetProperty(ref _title, value);
    }

    private string _keywords;
    public string Keywords
    {
        get => _keywords;
        set => SetProperty(ref _keywords, value);
    }

    private int _severity;
    public int Severity
    {
        get => _severity;
        set => SetProperty(ref _severity, value);
    }

    private int _pri;
    public int Pri
    {
        get => _pri;
        set => SetProperty(ref _pri, value);
    }

    private string _type;
    public string Type
    {
        get => _type;
        set => SetProperty(ref _type, value);
    }

    private string _os;
    public string Os
    {
        get => _os;
        set => SetProperty(ref _os, value);
    }

    private string _browser;
    public string Browser
    {
        get => _browser;
        set => SetProperty(ref _browser, value);
    }

    private string _hardware;
    public string Hardware
    {
        get => _hardware;
        set => SetProperty(ref _hardware, value);
    }

    private string _steps;
    public string Steps
    {
        get => _steps;
        set => SetProperty(ref _steps, value);
    }

    private string _status;
    public string Status
    {
        get => _status;
        set => SetProperty(ref _status, value);
    }

    private string _subStatus;
    public string SubStatus
    {
        get => _subStatus;
        set => SetProperty(ref _subStatus, value);
    }

    private string _resolution;
    public string Resolution
    {
        get => _resolution;
        set => SetProperty(ref _resolution, value);
    }

    private bool _deleted;
    public bool Deleted
    {
        get => _deleted;
        set => SetProperty(ref _deleted, value);
    }

    private DateTime? _openedDate;
    public DateTime? OpenedDate
    {
        get => _openedDate;
        set => SetProperty(ref _openedDate, value);
    }

    private DateTime? _assignedDate;
    public DateTime? AssignedDate
    {
        get => _assignedDate;
        set => SetProperty(ref _assignedDate, value);
    }

    private DateTime? _resolvedDate;
    public DateTime? ResolvedDate
    {
        get => _resolvedDate;
        set => SetProperty(ref _resolvedDate, value);
    }

    private DateTime? _closedDate;
    public DateTime? ClosedDate
    {
        get => _closedDate;
        set => SetProperty(ref _closedDate, value);
    }

    private ZenDaoUser _openedBy;
    public ZenDaoUser OpenedBy
    {
        get => _openedBy;
        set => SetProperty(ref _openedBy, value);
    }

    private ZenDaoUser _assignedTo;
    public ZenDaoUser AssignedTo
    {
        get => _assignedTo;
        set => SetProperty(ref _assignedTo, value);
    }

    private ZenDaoUser _lastEditedBy;
    public ZenDaoUser LastEditedBy
    {
        get => _lastEditedBy;
        set => SetProperty(ref _lastEditedBy, value);
    }

    private string _executionName;
    public string ExecutionName
    {
        get => _executionName;
        set => SetProperty(ref _executionName, value);
    }

    private string _storyTitle;
    public string StoryTitle
    {
        get => _storyTitle;
        set => SetProperty(ref _storyTitle, value);
    }

    private string _projectName;
    public string ProjectName
    {
        get => _projectName;
        set => SetProperty(ref _projectName, value);
    }

    private List<object> _files = new();
    public List<object> Files
    {
        get => _files;
        set => SetProperty(ref _files, value);
    }

    #region UI扩展属性

    public string SeverityText =>
        Severity switch
        {
            1 => "致命",
            2 => "严重",
            3 => "一般",
            4 => "提示",
            _ => "未知"
        };

    public string PriText =>
        Pri switch
        {
            1 => "P1",
            2 => "P2",
            3 => "P3",
            4 => "P4",
            _ => "-"
        };

    #endregion
}

public class ZenDaoStory : BindableBase
{
    private int _id;
    [JsonProperty("id")] // 禅道返回的是字符串 "1"，Json.NET 会自动转为 int
    public int Id
    {
        get => _id;
        set => SetProperty(ref _id, value);
    }

    // 关键修复：Parent 可能返回 [] 或 "0" 或 123
    private object _parent;
    [JsonProperty("parent")]
    public object Parent
    {
        get => _parent;
        set => SetProperty(ref _parent, value);
    }

    // 辅助属性：方便在代码中获取真实的 ParentId
    [JsonIgnore]
    public int ParentId
    {
        get
        {
            if (Parent == null || Parent is JArray) return 0;
            if (int.TryParse(Parent.ToString(), out int id)) return id;
            return 0;
        }
    }

    private int _product;
    [JsonProperty("product")]
    public int Product
    {
        get => _product;
        set => SetProperty(ref _product, value);
    }

    private int _branch;
    public int Branch
    {
        get => _branch;
        set => SetProperty(ref _branch, value);
    }

    private int _module;
    public int Module
    {
        get => _module;
        set => SetProperty(ref _module, value);
    }

    private string _title;
    [JsonProperty("title")]
    public string Title
    {
        get => _title;
        set => SetProperty(ref _title, value);
    }

    private string _keywords;
    public string Keywords
    {
        get => _keywords;
        set => SetProperty(ref _keywords, value);
    }

    private string _type;
    public string Type
    {
        get => _type;
        set => SetProperty(ref _type, value);
    }

    private StoryCategory _category = StoryCategory.Feature;
    [JsonProperty("category")]
    public StoryCategory Category
    {
        get => _category;
        set
        {
            if (SetProperty(ref _category, value))
                RaisePropertyChanged(nameof(CategoryDisplay));
        }
    }

    private int _pri;
    [JsonProperty("pri")]
    public int Pri
    {
        get => _pri;
        set => SetProperty(ref _pri, value);
    }

    // 这里的 estimate 在 JSON 中是字符串 "0.00"
    private double _estimate;
    [JsonProperty("estimate")]
    public double Estimate
    {
        get => _estimate;
        set => SetProperty(ref _estimate, value);
    }

    private StoryStatus _status = StoryStatus.Active;
    [JsonProperty("status")]
    public StoryStatus Status
    {
        get => _status;
        set
        {
            if (SetProperty(ref _status, value))
                RaisePropertyChanged(nameof(StatusText));
        }
    }

    private StoryStage _stage = StoryStage.Wait;
    [JsonProperty("stage")]
    public StoryStage Stage
    {
        get => _stage;
        set
        {
            if (SetProperty(ref _stage, value))
                RaisePropertyChanged(nameof(StageText));
        }
    }

    private string _spec;
    [JsonProperty("spec")]
    public string Spec
    {
        get => _spec;
        set
        {
            if (SetProperty(ref _spec, value))
            {
                // 当 Spec 变化时，通知 UI 刷新 PlainSpec
                RaisePropertyChanged(nameof(PlainSpec));
            }
        }
    }

    // 只读属性，供 UI 绑定使用；允许写回，否则编辑框输入会被静默丢弃
    [JsonIgnore]
    public string PlainSpec
    {
        get => HtmlHelper.StripTags(Spec);
        set
        {
            if (value == HtmlHelper.StripTags(Spec)) return;
            Spec = value;
        }
    }


    private string _verify;
    [JsonProperty("verify")]
    public string Verify
    {
        get => _verify;
        set
        {
            if (SetProperty(ref _verify, value))
            {
                RaisePropertyChanged(nameof(PlainVerify));
            }
        }
    }

    [JsonIgnore]
    public string PlainVerify
    {
        get => HtmlHelper.StripTags(Verify);
        set
        {
            if (value == HtmlHelper.StripTags(Verify)) return;
            Verify = value;
        }
    }

    private int _version;
    public int Version
    {
        get => _version;
        set => SetProperty(ref _version, value);
    }

    private bool _deleted;
    public bool Deleted
    {
        get => _deleted;
        set => SetProperty(ref _deleted, value);
    }

    // 关键修复：OpenedBy 在 JSON 中是对象
    private ZenDaoUser _openedBy;
    [JsonProperty("openedBy")]
    public ZenDaoUser OpenedBy
    {
        get => _openedBy;
        set
        {
            if (SetProperty(ref _openedBy, value))
                RaisePropertyChanged(nameof(OpenedInfo));
        }
    }


    private DateTime? _openedDate;
    [JsonProperty("openedDate")]
    public DateTime? OpenedDate
    {
        get => _openedDate;
        set
        {
            if (SetProperty(ref _openedDate, value))
            {
                // 当原始日期改变时，通知 UI 刷新格式化后的属性
                RaisePropertyChanged(nameof(OpenedDateDisplay));
            }
        }
    }

    // 关键修复：AssignedTo 在 JSON 中是对象
    private ZenDaoUser _assignedTo;
    [JsonProperty("assignedTo")]
    public ZenDaoUser AssignedTo
    {
        get => _assignedTo;
        set
        {
            if (SetProperty(ref _assignedTo, value))
                RaisePropertyChanged(nameof(AssignedInfo));
        }
    }


    private DateTime? _assignedDate;
    [JsonProperty("assignedDate")]
    public DateTime? AssignedDate
    {
        get => _assignedDate;
        set
        {
            if (SetProperty(ref _assignedDate, value))
            {
                RaisePropertyChanged(nameof(AssignedDateDisplay));
            }
        }
    }

    private ZenDaoUser _lastEditedBy;
    public ZenDaoUser LastEditedBy
    {
        get => _lastEditedBy;
        set
        {
            if (SetProperty(ref _lastEditedBy, value))
                RaisePropertyChanged(nameof(LastEditedInfo));
        }
    }

    private List<object> _children = new();
    public List<object> Children
    {
        get => _children;
        set => SetProperty(ref _children, value);
    }

    private DateTime? _lastEditedDate;
    public DateTime? LastEditedDate
    {
        get => _lastEditedDate;
        set
        {
            if (SetProperty(ref _lastEditedDate, value))
                RaisePropertyChanged(nameof(LastEditedInfo));
        }
    }

    private bool _isSelectedForAnalysis;
    public bool IsSelectedForAnalysis
    {
        get => _isSelectedForAnalysis;
        set => SetProperty(ref _isSelectedForAnalysis, value);
    }


    private bool _hasLocalAiCache;
    /// <summary>
    /// 本地是否存在已持久化的 AI 分析记录
    /// </summary>
    public bool HasLocalAiCache
    {
        get => _hasLocalAiCache;
        set => SetProperty(ref _hasLocalAiCache, value);
    }


    // 增加一个辅助方法获取中文描述，方便 UI 显示
    [JsonIgnore]
    public string CategoryDisplay => GetEnumDescription(Category);

    [JsonIgnore]
    public string StatusText => GetEnumDescription(Status);

    [JsonIgnore]
    public string StageText => GetEnumDescription(Stage);

    private string GetEnumDescription(Enum value)
    {
        var field = value.GetType().GetField(value.ToString());
        var attr = field.GetCustomAttributes(typeof(DescriptionAttribute), false).FirstOrDefault() as DescriptionAttribute;
        return attr?.Description ?? value.ToString();
    }


    [JsonIgnore]
    public string OpenedDateDisplay => FormatZenTaoDate(OpenedDate);

    [JsonIgnore]
    public string AssignedDateDisplay => FormatZenTaoDate(AssignedDate);

    /// <summary>
    /// 统一格式化逻辑
    /// </summary>
    private string FormatZenTaoDate(DateTime? dt)
    {
        if (!dt.HasValue) return "-";

        // 禅道的特殊逻辑：如果是 1970 或 1969 年（Unix 时间戳 0 点偏移），通常表示“未设置”
        if (dt.Value.Year <= 1970) return "-";

        // 返回你想要的格式，例如：2026-05-07 08:54
        return dt.Value.ToString("yyyy-MM-dd HH:mm");
    }
    // 需求的一生：显示格式化
    [JsonIgnore]
    public string OpenedInfo => OpenedBy == null && OpenedDate == null
        ? "-"
        : $"{OpenedBy?.Realname ?? OpenedBy?.Account ?? "-"} 于 {OpenedDateDisplay}";

    [JsonIgnore]
    public string AssignedInfo => AssignedTo == null && AssignedDate == null
        ? "-"
        : $"{AssignedTo?.Realname ?? AssignedTo?.Account ?? "-"} 于 {AssignedDateDisplay}";

    [JsonIgnore]
    public string LastEditedInfo => LastEditedBy == null && LastEditedDate == null
        ? "-"
        : $"{LastEditedBy?.Realname ?? LastEditedBy?.Account ?? "-"} 于 {(LastEditedDate.HasValue ? LastEditedDate.Value.ToString("yyyy-MM-dd HH:mm:ss") : "-")}";



    #region UI扩展属性

    public string PriText => Pri switch
    {
        1 => "P1",
        2 => "P2",
        3 => "P3",
        4 => "P4",
        _ => "-"
    };

    #endregion
}

/// <summary>
/// 单条持久化记录模型（拆分 Word 分析与 AI 分析）
/// </summary>
public class StoryAnalysisRecord
{
    public int StoryId { get; set; }
    public string Title { get; set; }

    /// <summary>
    /// AI 深度分析结果
    /// </summary>
    public string AiAnalysis { get; set; }

    /// <summary>
    /// Word 文档导入分析原稿
    /// </summary>
    public string ImportedAnalysis { get; set; }

    public DateTime AnalyzedTime { get; set; }
    public string TemplateUsed { get; set; }
}

/// <summary>
/// AI 分析模板
/// </summary>
public class AnalysisTemplate
{
    public string Name { get; set; }
    public string PromptInstruction { get; set; }
}

/// <summary>
/// 需求分析展示模型
/// </summary>
public class StoryAnalysisItem : BindableBase
{
    public ZenDaoStory Story { get; set; }

    // 1. Word 导入的分析内容
    private string _importedAnalysis;
    public string ImportedAnalysis
    {
        get => _importedAnalysis;
        set
        {
            if (SetProperty(ref _importedAnalysis, value))
            {
                RaisePropertyChanged(nameof(HasAnalyzed));
                RaisePropertyChanged(nameof(HasImportedAnalysis));
            }
        }
    }
    public bool HasImportedAnalysis => !string.IsNullOrWhiteSpace(ImportedAnalysis);

    // 2. AI 深度分析内容
    private string _aiAnalysis;
    public string AiAnalysis
    {
        get => _aiAnalysis;
        set
        {
            if (SetProperty(ref _aiAnalysis, value))
            {
                RaisePropertyChanged(nameof(HasAnalyzed));
                RaisePropertyChanged(nameof(HasAiAnalysis));
            }
        }
    }
    public bool HasAiAnalysis => !string.IsNullOrWhiteSpace(AiAnalysis);

    // 3. 只要两者有一个有值，徽章就显示“已分析”
    public bool HasAnalyzed => (HasImportedAnalysis || HasAiAnalysis) && !IsAnalyzing;

    private bool _isAnalyzing;
    public bool IsAnalyzing
    {
        get => _isAnalyzing;
        set
        {
            if (SetProperty(ref _isAnalyzing, value))
            {
                RaisePropertyChanged(nameof(HasAnalyzed));
            }
        }
    }

    private bool _isExpanded;
    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (SetProperty(ref _isExpanded, value) && value)
            {
                // 只要展开过一次，就永久标记为"已加载"，
                // 之后即便再次折叠，HasEverExpanded 也保持 true，
                // 避免重复触发 Markdig 解析
                HasEverExpanded = true;
            }
        }
    }

    private bool _hasEverExpanded;
    public bool HasEverExpanded
    {
        get => _hasEverExpanded;
        private set => SetProperty(ref _hasEverExpanded, value);
    }


    private bool _isSelectedForExport = true;
    public bool IsSelectedForExport
    {
        get => _isSelectedForExport;
        set => SetProperty(ref _isSelectedForExport, value);
    }

    // AI 内容的手动编辑模式开关
    private bool _isEditingAi;
    public bool IsEditingAi
    {
        get => _isEditingAi;
        set => SetProperty(ref _isEditingAi, value);
    }
}

/// <summary>
/// 拆解出的结构化需求对象
/// </summary>
public class ParsedStoryRequirement
{
    public int StoryId { get; set; }
    public string Title { get; set; }
    public string SpecDescription { get; set; }     // 提取出的需求背景/目标
    public string MarkdownAnalysis { get; set; }   // 转换后的完整 Markdown 分析文本
}
