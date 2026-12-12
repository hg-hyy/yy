using Core.Enums;
using Newtonsoft.Json;
using System.Collections.ObjectModel;

namespace Core.Models;

/// <summary>菜单匹配规则的可绑定包装</summary>
public class MenuRuleVM : BindableBase
{
    private string _resourceUrlContains = "";
    public string ResourceUrlContains
    {
        get => _resourceUrlContains;
        set => SetProperty(ref _resourceUrlContains, value);
    }

    private string _strategyName = "default";
    public string StrategyName
    {
        get => _strategyName;
        set => SetProperty(ref _strategyName, value);
    }
}

/// <summary>自定义功能测试项的可绑定包装</summary>
public class CustomFuncVM : BindableBase
{
    private string _resourceName = "";
    public string ResourceName
    {
        get => _resourceName;
        set => SetProperty(ref _resourceName, value);
    }

    private string _functionName = "";
    public string FunctionName
    {
        get => _functionName;
        set => SetProperty(ref _functionName, value);
    }

    private string _clickSelector = "";
    public string ClickSelector
    {
        get => _clickSelector;
        set => SetProperty(ref _clickSelector, value);
    }

    private bool _isNewBrowserTab;
    public bool IsNewBrowserTab
    {
        get => _isNewBrowserTab;
        set => SetProperty(ref _isNewBrowserTab, value);
    }

    private string _strategyName = "default";
    public string StrategyName
    {
        get => _strategyName;
        set => SetProperty(ref _strategyName, value);
    }
}

// ── 性能阈值配置 ──────────────────
public class PerformanceThresholds
{
    /// <summary>优秀：加载时间低于此值（ms）</summary>
    public int ExcellentMs { get; set; } = 1000;

    /// <summary>通过：加载时间低于此值（ms），超过则为"慢"</summary>
    public int PassMs { get; set; } = 3000;
}

// ── 单条性能记录 ──────────────────
public enum PerformanceStatus
{
    Excellent = 0,   // 优秀
    Pass = 1,        // 通过（警告）
    Slow = 2,        // 不通过
    Error = -1       // 出错
}

/// <summary>
/// 一次页面加载的**前端核心指标**（2026-11-17 第 2 步）。
///
/// <para><b>为什么要有它</b>：<c>LoadTimeMs</c> 只是"从 postMessage 跳到页面就绪"的墙钟时长，
/// 它变了却说不清是"渲染慢了"还是"接口慢了"。五个 Web Vitals 才能把责任分开：
/// FCP/LCP 是渲染，CLS 是布局稳定，TBT 是主线程阻塞，最慢资源指向具体请求。</para>
///
/// <para><b>口径</b>：全部从被测页面自己的 <c>PerformanceObserver(buffered:true)</c> 取，
/// 用测量开始时的 <c>performance.now()</c> 做下界过滤 —— SPA 里同一个 document 会跨多个菜单，
/// 不过滤就会把"应用启动时的 LCP"算到最后一个菜单头上。</para>
/// </summary>
public class WebVitals
{
    /// <summary>首次内容绘制（ms，自文档起点；跨文档时为整篇，同文档时为本次增量）。</summary>
    public double FcpMs { get; set; }

    /// <summary>最大内容绘制（ms）。浏览器只在有候选时上报，0 表示没采到。</summary>
    public double LcpMs { get; set; }

    /// <summary>LCP 对应元素的标签名（排查用，说明"大图还是正文"）。</summary>
    public string LcpElement { get; set; } = "";

    /// <summary>累计布局偏移（无单位，<see cref="IsClsGood"/> &lt;0.1 为好）。</summary>
    public double Cls { get; set; }

    /// <summary>总阻塞时间（ms，长任务超出 50ms 的部分之和的近似）。</summary>
    public double TbtMs { get; set; }

    /// <summary>DOMContentLoaded（ms）。只有整篇文档加载时才填（增量场景为 0）。</summary>
    public double DomContentLoadedMs { get; set; }

    /// <summary>load 事件（ms）。同上。</summary>
    public double LoadEventMs { get; set; }

    /// <summary>本次窗口内最慢的若干条资源（名字尾部 + 毫秒），最多 3 条。</summary>
    public List<WebVitalResource> SlowestResources { get; set; } = new();

    public bool IsClsGood => Cls < 0.1;
    public bool IsLcpGood => LcpMs > 0 && LcpMs <= 2500;
    public bool IsTbtGood => TbtMs <= 200;
}

/// <summary>一条慢资源：只留文件名尾巴，长 URL 会把一行摘要撑爆。</summary>
public class WebVitalResource
{
    public string Name { get; set; } = "";
    public double Ms { get; set; }
}

public class PerformanceRecord
{
    public string MenuName { get; set; } = "";
    public string FuncType { get; set; } = "菜单页面";   // 菜单页面 / 自定义功能
    public long LoadTimeMs { get; set; }
    public PerformanceStatus Status { get; set; }
    public string StatusText => Status switch
    {
        PerformanceStatus.Excellent => "优秀",
        PerformanceStatus.Pass => "通过（警告）",
        PerformanceStatus.Slow => "不通过",
        PerformanceStatus.Error => "出错",
        _ => "未知"
    };
    public string Remark { get; set; } = "";

    /// <summary>前端核心指标（null = 本次没采，如出错页或关闭了采集）。</summary>
    public WebVitals? Vitals { get; set; }

    /// <summary>
    /// 这次实际测到的页面地址（iframe 页取 iframe 的 Url，路由页取主文档）。
    /// ★ 2026-11-17：Lighthouse 要“测指定页”就得先知道每页的地址；
    ///   没有它只能测 SPA 主壳，等于全站共用一个分数。
    /// </summary>
    public string PageUrl { get; set; } = "";

    public DateTime Timestamp { get; set; } = DateTime.Now;
}

// ── 菜单项（从接口解析后的标准格式）
public class MenuItem
{
    public string Id { get; set; } = "";
    public string ResourceType { get; set; } = "";   // 1=顶部 2=左侧 3=目录
    public string RouteType { get; set; } = "";      // 1=路由页 其他=iframe
    public string IframeName { get; set; } = "";
    public string IframeUrl { get; set; } = "";
    public string ResourceUrl { get; set; } = "";
    public string MenuCode { get; set; } = "";
    public string MenuName { get; set; } = "";
    public string MenuNameAll { get; set; } = "";    // 带完整路径：父菜单→子菜单
    public int Level { get; set; } = 1;
}

// ── 菜单匹配规则 ─────────────────
public class MenuRule
{
    public string? Id { get; set; }
    public string? ResourceId { get; set; }
    public string? ResourceName { get; set; }
    public string? ResourceUrl { get; set; }
    public string? ResourceUrlContains { get; set; }

    // --- 新增：通过名称引用策略 ---
    public string? StrategyName { get; set; }

    /// <summary>该规则对应的等待策略（覆盖默认策略）</summary>
    public List<WaitStrategy> Strategy { get; set; } = new();
}

// ── 等待策略（等价于 JS 版的 strategy 数组元素）──────────────────
public class WaitStrategy
{
    public string? Selector { get; set; }     // 等待此元素
    public string State { get; set; } = "visible";
    public bool IsAll { get; set; }           // 等待所有匹配元素
    public int Sleep { get; set; }            // 固定等待 ms（优先于 selector）
}

// ── 自定义功能测试项 ─────────────
public class CustomFuncItem
{
    // 菜单定位（至少提供一个）
    public string? Id { get; set; }
    public string? ResourceId { get; set; }
    public string? ResourceName { get; set; }
    public string? ResourceUrl { get; set; }
    public string? ResourceUrlContains { get; set; }

    public string FunctionName { get; set; } = "";
    public string ClickSelector { get; set; } = "";  // 点击的元素
    public bool IsNewBrowserTab { get; set; }        // 是否弹出新 Tab
    public List<WaitStrategy> Strategy { get; set; } = new();
}

// ── 整体配置 ─────────────────────
public class PerformanceTestConfig
{
    public string WebsiteTitle { get; set; } = "待测系统";

    //public string WebsiteUrl { get; set; } = "";

    public PerformanceThresholds Thresholds { get; set; } = new();

    public bool TestMenuPage { get; set; } = true;
    public bool TestCustomFunc { get; set; } = false;

    public List<string> ExcludeKeywords { get; set; } = new();

    /// <summary>
    /// 是否采集 Web Vitals（默认开）。关掉只省 150ms/页，不会让 LoadTimeMs 变准。
    /// </summary>
    public bool CollectVitals { get; set; } = true;

    /// <summary>
    /// 网络档位（<c>off</c> / <c>4g</c> / <c>3g</c> / <c>slow3g</c>）。
    /// ★ 默认 <c>off</c>：限速会改变测得的时长，不能悄悄改用户看到的数。
    /// </summary>
    public string NetworkProfile { get; set; } = "off";

    /// <summary>
    /// 是否在跑完后追加一次 Lighthouse 评分（默认关）。
    /// ★ 一次 30~60 秒：42 页巡检里逐页跑要半小时，所以只在明确要"对外评分"时开。
    /// </summary>
    public bool EnableLighthouse { get; set; }

    /// <summary>
    /// Lighthouse 评分目标地址。留空 = 自动取**本次最慢的非出错页**（比 SPA 主壳有意义）。
    /// ★ 要“登录页评分”或“某个特定菜单评分”时在这里填。
    /// </summary>
    public string LighthouseUrl { get; set; } = "";

    /// <summary>
    /// 巡检时的本进程内存软上限（MB，0 = 不检查）。
    /// ★ 2026-11-17：实测 30 页巡检跑到第 14 页时浏览器进程先死、13 秒后本进程 OOM 崩溃。
    /// 宁可**主动停下并说清原因**，也不要让整个程序被内存拖死 —— 已测的页仍有报告价值。
    /// </summary>
    public int MemoryGuardMb { get; set; } = 3072;

    /// <summary>菜单过滤谓词（null = 全部测试）</summary>
    [JsonIgnore]
    public Func<MenuItem, bool>? MenuFilter { get; set; }

    /// <summary>针对特定菜单的规则（覆盖默认策略）</summary>
    public List<MenuRule> MenuRules { get; set; } = new();

    /// <summary>自定义功能测试列表</summary>
    public List<CustomFuncItem> CustomFunctions { get; set; } = new();

    /// <summary>
    /// 默认等待策略：等待 .el-loading-mask 消失 + 主内容区出现
    /// 对应 JS 版的 config.strategy.default
    /// </summary>
    public Dictionary<string, List<WaitStrategy>> Strategies { get; set; } = new()
    {
        ["default"] = new List<WaitStrategy>
        {
            new WaitStrategy { Selector = ".el-loading-mask", State = "hidden", Sleep = 0 },
            new WaitStrategy { Selector = ".el-table__body-wrapper, .el-form, .el-card, main, #app", State = "visible" }
        },
        // 物联网页面
        ["iotWeb"] = new List<WaitStrategy>
        {
            new WaitStrategy { Selector = ":is(#app, #App)", State = "visible" },
            new WaitStrategy { Sleep = 300 },
            new WaitStrategy { Selector = "text=请稍后, .el-form, .el-card, main", State = "hidden" ,IsAll=true}
        },
        // 应用开发平台页面
        ["rpf5"] = new List<WaitStrategy>
        {
            new WaitStrategy { Selector = "#main-view-id>.view-content", State = "visible" },
            new WaitStrategy { Sleep = 300 },
            new WaitStrategy { Selector = "text=正在查询", State = "hidden", IsAll = true },
        },
        // 系统日志页面
        ["systemLog"] = new List<WaitStrategy>
        {
            new  WaitStrategy{ Selector="",State="",IsAll=true},
            new WaitStrategy { Sleep = 300 },

            new  WaitStrategy{ Selector="text=正在加载",State="hidden",IsAll=true}
        },
        // 数采网关
        ["scwg"] = new List<WaitStrategy>
        {
            new WaitStrategy{ Selector="",State="",IsAll=true},
            new WaitStrategy { Sleep = 300 },
            new WaitStrategy { Selector = ".el-loading-mask", State = "hidden", Sleep = 0 },

        }
    };

    [JsonIgnore]
    public List<WaitStrategy> DefaultStrategy { get; set; } = new()
    {
        new WaitStrategy { Selector = ".el-loading-mask", State = "hidden", Sleep = 0 },
        new WaitStrategy { Selector = ".el-table__body-wrapper, .el-form, .el-card, main, #app", State = "visible" }
    };
}

// ── 单次性能测试汇总结果 ─────────
public class PerformanceTestResult
{
    public List<PerformanceRecord> Records { get; set; } = new();

    /// <summary>可选的 Lighthouse 评分（null = 本次没跑；默认不跑）。</summary>
    public LighthouseSummary? Lighthouse { get; set; }

    /// <summary>中途停止的原因（空 = 正常跑完）。报告据此加一条"只含已测页"的说明。</summary>
    public string? AbortReason { get; set; }
    public DateTime StartTime { get; set; } = DateTime.Now;
    public DateTime EndTime { get; set; }

    public int TotalCount => Records.Count;
    public int SuccessCount => Records.Count(r => r.Status >= 0);
    public int ErrorCount => Records.Count(r => r.Status == PerformanceStatus.Error);
    public int SlowCount => Records.Count(r => r.Status == PerformanceStatus.Slow);
    public double AvgLoadMs => Records.Where(r => r.Status >= 0).Select(r => (double)r.LoadTimeMs)
                                      .DefaultIfEmpty(0).Average();
}

// ── TestRunContext 扩展：携带性能记录 ────────────────────────────
// （追加到已有的 TestRunContext 分部类，此处单独定义避免直接改原文件）
public class PerformanceRunContext
{
    public List<PerformanceRecord> PerfRecords { get; } = new();

    /// <summary>记录一条性能数据</summary>
    public PerformanceRecord Record(
        string menuName, string funcType,
        long loadMs, PerformanceTestConfig config, string remark = "")
    {
        var status = loadMs > config.Thresholds.PassMs ? PerformanceStatus.Slow
                   : loadMs > config.Thresholds.ExcellentMs ? PerformanceStatus.Pass
                   : PerformanceStatus.Excellent;

        var rec = new PerformanceRecord
        {
            MenuName = menuName,
            FuncType = funcType,
            LoadTimeMs = loadMs,
            Status = status,
            Remark = remark,
            Timestamp = DateTime.Now
        };
        PerfRecords.Add(rec);
        return rec;
    }

    public PerformanceRecord RecordError(string menuName, string funcType, string error)
    {
        var rec = new PerformanceRecord
        {
            MenuName = menuName,
            FuncType = funcType,
            Status = PerformanceStatus.Error,
            Remark = error,
            Timestamp = DateTime.Now
        };
        PerfRecords.Add(rec);
        return rec;
    }
}

/// <summary>
/// 单个菜单页面的实时测试状态（对应 ListBox 的二级行）
/// </summary>
public class MenuTestItem : BindableBase
{
    public MenuItem Menu { get; init; } = null!;

    // ── 显示名 ──────
    public string DisplayName => Menu.MenuName;
    public string FullPath => Menu.MenuNameAll;

    // ── 状态 ────────
    private MenuTestStatus _status = MenuTestStatus.Pending;
    public MenuTestStatus Status
    {
        get => _status;
        set => SetProperty(ref _status, value);
    }

    // ── 耗时（ms）──
    private long _loadTimeMs;
    public long LoadTimeMs
    {
        get => _loadTimeMs;
        set
        {
            if (SetProperty(ref _loadTimeMs, value))
                RaisePropertyChanged(nameof(LoadTimeDisplay));
        }
    }

    public string LoadTimeDisplay => _status switch
    {
        MenuTestStatus.Running => "测试中...",
        MenuTestStatus.Passed => $"{LoadTimeMs / 1000.0:F2}s",
        MenuTestStatus.Failed => "失败",
        MenuTestStatus.Skipped => "已跳过",
        _ => "-"
    };

    // ── 状态文字 ─────
    public string StatusText => _status switch
    {
        MenuTestStatus.Passed when LoadTimeMs <= 1000 => "优秀",
        MenuTestStatus.Passed when LoadTimeMs <= 3000 => "通过",
        MenuTestStatus.Passed => "较慢",
        MenuTestStatus.Failed => "失败",
        MenuTestStatus.Running => "运行中",
        MenuTestStatus.Skipped => "跳过",
        _ => "等待"
    };

    // ── 错误信息 ──────
    private string? _errorMessage;
    public string? ErrorMessage
    {
        get => _errorMessage;
        set => SetProperty(ref _errorMessage, value);
    }

}

// <summary>
/// 一级菜单分组（对应 Expander 行）
/// </summary>
public class MenuGroupItem : BindableBase
{
    public string GroupName { get; init; } = string.Empty;

    public ObservableCollection<MenuTestItem> Children { get; } = new();

    private MenuGroupStatus _status = MenuGroupStatus.Pending;
    public MenuGroupStatus Status
    {
        get => _status;
        set => SetProperty(ref _status, value);
    }

    // 有任一子项在运行/完成时，自动展开
    private bool _isExpanded;
    public bool IsExpanded
    {
        get => _isExpanded;
        set => SetProperty(ref _isExpanded, value);
    }

    // 统计信息
    public int TotalCount => Children.Count;
    public int PassedCount => Children.Count(c => c.Status == MenuTestStatus.Passed);
    public int FailedCount => Children.Count(c => c.Status == MenuTestStatus.Failed);

    public string SummaryText
    {
        get
        {
            if (_status == MenuGroupStatus.Pending) return $"{TotalCount} 个页面";
            if (_status == MenuGroupStatus.Running) return "测试中...";
            return $"{PassedCount}/{TotalCount}  失败:{FailedCount}";
        }
    }

    /// <summary>
    /// 某子项状态变更后，更新分组整体状态
    /// </summary>
    public void RefreshStatus()
    {
        bool anyRunning = Children.Any(c => c.Status == MenuTestStatus.Running);
        bool anyPending = Children.Any(c => c.Status == MenuTestStatus.Pending);
        bool anyFailed = Children.Any(c => c.Status == MenuTestStatus.Failed);
        bool allDone = Children.All(c =>
            c.Status is MenuTestStatus.Passed or MenuTestStatus.Failed or MenuTestStatus.Skipped);

        Status = anyRunning ? MenuGroupStatus.Running
               : allDone && anyFailed ? MenuGroupStatus.Failed
               : allDone ? MenuGroupStatus.Passed
               : MenuGroupStatus.Pending;

        RaisePropertyChanged(nameof(SummaryText));
        RaisePropertyChanged(nameof(PassedCount));
        RaisePropertyChanged(nameof(FailedCount));
    }


}

