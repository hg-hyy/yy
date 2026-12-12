using System;
using System.Collections.Generic;
using System.Linq;

namespace Core.Models;

/// <summary>
/// 左侧导航的一个页面。
///
/// ★ 为什么需要这个类：同一个页面在系统里其实有**三个平行名字**，历史上各写各的，
///   于是 agent 眼里"当前页面"经常是错的、切换也经常静默失败：
///   <list type="number">
///     <item><b>导航名 <see cref="Key"/></b>：经 <c>AiNavigationEvent</c> 发布、
///       由 <c>MainWindowViewModel.OnAiNavigateCommand</c> 分发的名字（如 <c>TestRunView</c>）。</item>
///     <item><b>CurrentView 值 <see cref="CurrentView"/></b>：导航落地后写进
///       <c>IStudioInterface.CurrentView</c> 的值。多数与 Key 相同，但资源管理器落地写的是
///       <c>ExplorerPanel</c>（不是 <c>Explorer</c>）—— 这是历史包袱，不能随便改，
///       <c>BuiltinTools.OpenResource</c> 靠它判断"是否已在资源面板"。</item>
///     <item><b>中文名 <see cref="Display"/></b>：给人（和模型）看的叫法。</item>
///   </list>
///   本类把三者绑在一处，新增页面只改这里。
/// </summary>
public sealed class StudioView
{
    /// <summary>导航名（AiNavigationEvent 发布值 / OnAiNavigateCommand 分发键）。</summary>
    public required string Key { get; init; }

    /// <summary>中文名，给用户与模型看。</summary>
    public required string Display { get; init; }

    /// <summary>导航落地后写入 <c>IStudioInterface.CurrentView</c> 的值。</summary>
    public required string CurrentView { get; init; }

    /// <summary>SwitchView 可接受的其它说法（中文 / 英文 / 简称），大小写不敏感。</summary>
    public string[] Aliases { get; init; } = [];

    /// <summary>该页面在左侧 ActivityBar 中的序号（0 起；-1 表示不在侧栏）。</summary>
    public int SidebarTag { get; init; } = -1;

    /// <summary>
    /// AI 能否直接导航过去。为 false 的是"内部子视图"（如 FlowView 是资源管理器里的一种呈现），
    /// 给了模型它也切不动，只会白跑一轮 —— 所以不进 <see cref="StudioViewCatalog.BuildMenuText"/> 的推荐清单。
    /// </summary>
    public bool AiNavigable { get; init; } = true;

    /// <summary>模型可读的一行描述，如「功能测试（测试执行）（TestRunView）」。</summary>
    public string Describe() => $"{Display}（{Key}）";
}

/// <summary>
/// 全产品页面目录 —— 导航名 / CurrentView 值 / 中文名的**单一真源**。
///
/// 用法：
/// <code>
/// if (!StudioViewCatalog.TryResolve(userInput, out var view)) { 提示可用清单 }
/// _eventAggregator.GetEvent&lt;AiNavigationEvent&gt;().Publish(view.Key);
/// </code>
/// </summary>
public static class StudioViewCatalog
{
    /// <summary>按左侧 ActivityBar 顺序排列（SidebarTag 与 MainWindow.xaml 的 Tag 一一对应）。</summary>
    public static readonly IReadOnlyList<StudioView> All =
    [
        new()
        {
            Key = "Explorer", Display = "资源管理器", CurrentView = "ExplorerPanel", SidebarTag = 0,
            Aliases = ["explorer", "资源", "资源管理器", "资源树", "文件", "tree", "workspace"],
        },
        new()
        {
            Key = "TestRunView", Display = "功能测试（测试执行）", CurrentView = "TestRunView", SidebarTag = 1,
            Aliases = ["test", "测试", "功能测试", "测试执行", "执行", "用例执行", "run"],
        },
        new()
        {
            Key = "CodegenView", Display = "代码生成（录制）", CurrentView = "CodegenView", SidebarTag = 2,
            Aliases = ["codegen", "code gen", "代码生成", "录制", "代码", "code"],
        },
        new()
        {
            Key = "SecurityToolsView", Display = "安全测试", CurrentView = "SecurityToolsView", SidebarTag = 3,
            Aliases = ["security", "安全", "安全测试", "漏洞", "nuclei"],
        },
        new()
        {
            Key = "MonitorView", Display = "稳定性测试", CurrentView = "MonitorView", SidebarTag = 4,
            Aliases = ["stability", "monitor", "稳定性", "稳定性测试", "稳定", "监控", "压测监控"],
        },
        new()
        {
            Key = "PerformanceView", Display = "性能测试", CurrentView = "PerformanceView", SidebarTag = 5,
            Aliases = ["perf", "performance", "性能", "性能测试", "压测"],
        },
        new()
        {
            Key = "DeployView", Display = "主机运维", CurrentView = "DeployView", SidebarTag = 6,
            Aliases = ["deploy", "运维", "主机", "主机运维", "ssh", "远程主机"],
        },
        new()
        {
            Key = "SosView", Display = "SOS 文档", CurrentView = "SosView", SidebarTag = 7,
            Aliases = ["sos", "sos文档", "文档", "文档管理", "在线文档"],
        },
        new()
        {
            Key = "ElectricalDesignView", Display = "电气设计", CurrentView = "ElectricalDesignView", SidebarTag = 8,
            Aliases = ["electrical", "电气", "电气设计", "电气图纸", "原理图", "图纸", "eplan", "plc"],
        },
        new()
        {
            Key = "MindFlowView", Display = "思维导图", CurrentView = "MindFlowView", SidebarTag = 9,
            Aliases = ["mindflow", "mind", "思维导图", "脑图", "流程图"],
        },
        new()
        {
            Key = "GitControlView", Display = "源代码管理", CurrentView = "GitControlView", SidebarTag = 10,
            Aliases = ["git", "源代码", "源代码管理", "版本", "版本控制", "提交", "分支"],
        },
        new()
        {
            // ★★★ 2026-12-07（G5）：任务中心。
            //   此前"看任务"只有状态栏角标弹出的浮层（`BackgroundTaskButton`）：
            //   ① 关掉浮层就看不见；② 只显示 `IBackgroundTaskService` 的**界面任务**，
            //   而 `BackgroundJobService` 的**持久作业**（`<logs>/bgjobs/*/index.json`）
            //   在桌面上完全不可见 —— 用户只能去 Web 端或读文件才知道有活跑完了。
            Key = "TasksView", Display = "任务中心", CurrentView = "TasksView", SidebarTag = 11,
            Aliases = ["tasks", "任务", "任务中心", "后台任务", "作业", "任务列表", "jobs", "background"],
        },
        new()
        {
            // ★★★ 2026-12-08（G9）：文件历史 / 回退。
            //   留底机制在每次覆盖写时自动工作，但此前只能靠聊天命令查看 —— 会话一关就没入口。
            //   页面把同一份数据摆出来，让"撤销刚才那次改动"变成一次点击。
            Key = "FileHistoryView", Display = "文件历史", CurrentView = "FileHistoryView", SidebarTag = 12,
            // 不用 "版本"：GitControlView 已占这个别名，重复会让 TryResolve 静默选错页面
            Aliases = ["history", "file history", "文件历史", "历史", "回退", "撤销", "undo", "checkpoint"],
        },

        // ── 不在侧栏、但由 AI / 编辑器内部导航过去的页面 ─────────────────
        new()
        {
            Key = "ScenarioView", Display = "场景编辑", CurrentView = "ScenarioView",
            Aliases = ["scenario", "场景", "场景编辑", "Gherkin", "gherkin"],
        },
        new()
        {
            Key = "HelloView", Display = "首页", CurrentView = "HelloView",
            Aliases = ["home", "首页", "起始页"],
        },
        new()
        {
            Key = "FlowView", Display = "流程图", CurrentView = "FlowView",
            Aliases = ["flow", "流程", "流程图", "flowchart"],
            // 资源管理器里的一种呈现方式（ExplorerPanelViewModel 自己会切），AI 没有对应导航分支
            AiNavigable = false,
        },
    ];

    /// <summary>给模型看的可用页面清单（一行一个，带序号与导航名）。</summary>
    public static string BuildMenuText() =>
        string.Join("\n", All.Where(v => v.AiNavigable).Select(v =>
            (v.SidebarTag >= 0 ? $"{v.SidebarTag}. " : "- ") + v.Describe()));

    /// <summary>
    /// 把用户/模型给的任意说法解析成页面。<paramref name="input"/> 依次匹配
    /// Key（大小写不敏感）→ CurrentView → 中文名/别名（大小写不敏感，去空格）。
    /// </summary>
    public static bool TryResolve(string? input, out StudioView view)
    {
        view = null!;
        if (string.IsNullOrWhiteSpace(input)) return false;

        var s = input.Trim();

        // ① 导航名 / CurrentView 精确（大小写不敏感）——最常见，先走快路径
        foreach (var v in All)
        {
            if (string.Equals(v.Key, s, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(v.CurrentView, s, StringComparison.OrdinalIgnoreCase))
            {
                view = v;
                return true;
            }
        }

        // ② 中文名 / 别名
        foreach (var v in All)
        {
            if (string.Equals(v.Display, s, StringComparison.OrdinalIgnoreCase) ||
                v.Aliases.Any(a => string.Equals(a, s, StringComparison.OrdinalIgnoreCase)))
            {
                view = v;
                return true;
            }
        }

        // ③ 容错：用户爱加"页/页面/视图/面板"，也爱吃掉括号里的说明
        var loose = s.TrimEnd('页', '面', '板')
                     .Replace("页面", "", StringComparison.Ordinal)
                     .Replace("视图", "", StringComparison.Ordinal)
                     .Replace("面板", "", StringComparison.Ordinal)
                     .Trim();
        if (loose.Length > 0 && !string.Equals(loose, s, StringComparison.Ordinal))
            return TryResolve(loose, out view);

        return false;
    }

    /// <summary>
    /// 把 <c>IStudioInterface.CurrentView</c> 的任意历史值翻成中文名。
    /// 认不出来就原样返回（宁可显示内部名，也不能显示"未知"让模型丢掉线索）。
    /// </summary>
    public static string DescribeCurrentView(string? currentView)
    {
        if (string.IsNullOrWhiteSpace(currentView)) return "未初始化";

        foreach (var v in All)
            if (string.Equals(v.CurrentView, currentView, StringComparison.OrdinalIgnoreCase))
                return v.Describe();

        return currentView;
    }

    /// <summary>取侧栏序号对应的页面（侧栏按钮 → 页面），找不到返回 null。</summary>
    public static StudioView? ForSidebarTag(int tag) =>
        All.FirstOrDefault(v => v.SidebarTag == tag);
}
