using Agent.Tools;
using Core.Models;
using Microsoft.Extensions.AI;

namespace Agent.Providers;

/// <summary>
/// AI 自愈 agent 的工具集策略（2026-10-16 token 优化）。
///
/// 背景：实测每次 LLM 调用的固定前缀 ~6700 token，其中 38 个 Playwright 工具的
/// JSON schema 序列化占 ~5250（78%）——指令才 ~1000。工具定义每请求全量发送，
/// 是输入 token 的最大头。
///
/// 策略：核心集（32 个，任何自愈场景都用得上：帧管理/等待/点击族/输入/读取/导航/滚动/按键）
/// + 条件集（按当前步骤的录制工具名与动作文本追加，如上传步骤才给 set_input_files）。
/// 安全阀：步骤自身的工具一定入选——AI 修好这一步需要的工具永远在手。
/// 仅用于 CreateTestAgent（自愈/执行 agent）；ChatAgent 等通用路径不受影响。
/// ★ 2026-11-08：核心集加 SnapshotInteractive / ClickByIndex 两个兜底定位工具。
///   为什么不放条件集：Select() 在每次建 Agent 时按 CurrentStep 算一次，Agent 跑起来之后
///   再也拿不到新工具——"等 SmartClick 失败两次再给它"在架构上不成立，兜底工具必须一开始
///   就在手里，否则等于没有。两个工具的 schema 很短（合计约 200 tok），换掉的是
///   "选择器猜错就死循环"这一类失败。
/// ★ 2026-11-09：再加 ListPages / SwitchToPage / ScrollPage / WaitForResponse。同理受
///   "建 Agent 时定死"约束：弹窗、无限加载、XHR 未回都是**随机在任意步骤冒出来**的，
///   按步骤关键词条件注入必然漏。四个 schema 合计约 300 tok，换掉的是三类整趟跑死。
/// </summary>
public static class ToolSetPolicy
{
    /// <summary>核心集：自愈任何步骤都可能用到（与步骤类型无关）。</summary>
    public static readonly HashSet<string> Core = new(StringComparer.OrdinalIgnoreCase)
    {
        // 导航
        "QuickNavigate", "NavigateAsync",
        // 多页面：window.open 出来的新窗口（导出预览/报表打印）必须能接管
        "ListPages", "SwitchToPage",
        // 点击族
        "SmartClick", "ForceClick", "JsClick", "ClickByText", "DoubleClick",
        // 输入（TypeBy* 变体按步骤条件追加）
        "SmartType", "TypeByPlaceholder", "TypeByCss",
        // 兜底定位：选择器猜不出来时的唯一出路（快照编号 → 按编号点击）
        "SnapshotInteractive", "ClickByIndex",
        // 帧管理
        "SwitchToIframe", "SwitchToMainFrame", "SwitchToFrameByUrl", "ListFrames",
        // 等待
        "SmartWaitForSelector", "SmartWaitForLoadState", "SmartWaitForTimeout",
        "WaitForModal", "WaitForNavigation",
        // 等接口返回：断言前等 XHR（networkidle 兜不住「点了查询结果还没回来」）
        "WaitForResponse",
        // 读取/执行 JS
        "SmartGetText", "SmartEvaluate", "GetAttribute",
        // 杂项小工具（ScrollPage 是页面级滚动，虚拟表格/无限加载取后续行靠它；
        // SetDialogPolicy 是原生 confirm 的处理开关，默认 accept，验"取消分支"时才切 dismiss）
        "SmartScrollIntoView", "ScrollPage", "PressKey", "ClearInput", "SetDialogPolicy",
    };

    /// <summary>条件集：步骤涉及某类操作时才注入（key=条件工具名）。</summary>
    private static readonly Dictionary<string, string[]> _conditional = new(StringComparer.OrdinalIgnoreCase)
    {
        // 录制工具名（snake_case，解析器规范名）→ 需要追加的 PascalCase 工具
        ["export_file"] = ["ExportFile"],
        ["hover"] = ["SmartHover"],
        ["type_by_label"] = ["TypeByLabel", "TypeByLabelJs"],
        ["type_by_nth"] = ["TypeByNth", "TypeByAttribute"],
        ["assert"] = ["SmartAssert", "AssertTextAsync"],
        ["assert_text"] = ["AssertTextAsync", "SmartAssert"],
        ["select_option"] = ["SmartSelectOption"],
        ["screenshot"] = ["SmartScreenshot"],
        ["set_input_files"] = ["SmartSetInputFiles"],
        ["check"] = ["Check", "Uncheck"],
        ["uncheck"] = ["Check", "Uncheck"],
    };

    /// <summary>
    /// 动作文本意图 → 追加工具（覆盖无 ToolName 的步骤）。
    /// ★ 2026-11-14：词在 IntentLexicon，这里只留「意图 → 工具名」的策略映射。
    /// </summary>
    private static readonly (string Intent, string Tool)[] _actionToolRules =
    [
        (IntentLexicon.ActExport, "ExportFile"),
        (IntentLexicon.ActUpload, "SmartSetInputFiles"),
        (IntentLexicon.ActCheck, "Check"),
        (IntentLexicon.ActAssert, "SmartAssert"),
        (IntentLexicon.ActVerify, "AssertTextAsync"),
        (IntentLexicon.ActHover, "SmartHover"),
        (IntentLexicon.ActProtocol, "ProtocolCall"),
    ];

    private static readonly (string Keyword, string Tool)[] _actionKeywords =
        _actionToolRules
            .SelectMany(r => IntentLexicon.Flat(r.Intent).Select(k => (Keyword: k, r.Tool)))
            .ToArray();

    /// <summary>
    /// 解析器规范名（snake_case）→ 真实导出的 PascalCase 工具名。
    /// ★ 2026-10-16：安全阀原实现直接 <c>wanted.Add(step.ToolName)</c>，而 ToolName 是
    /// 解析器产的 snake_case（click_by_text/type/double_click…）——直查 PascalCase
    /// 函数名恒不匹配，「步骤自身工具一定入选」对绝大多数步骤失守。本映射表 + 通用
    /// 转换兜底修复之。AI 固化步骤自带 PascalCase（如 ClickByText）时原样命中。
    /// </summary>
    private static readonly Dictionary<string, string> _canonicalToPascal = new(StringComparer.OrdinalIgnoreCase)
    {
        ["click"] = "SmartClick",
        ["click_by_text"] = "ClickByText",
        ["type"] = "SmartType",
        ["navigate"] = "NavigateAsync",
        ["assert"] = "SmartAssert",
        ["assert_text"] = "AssertTextAsync",
        ["select_option"] = "SmartSelectOption",
        ["screenshot"] = "SmartScreenshot",
        ["set_input_files"] = "SmartSetInputFiles",
        ["check"] = "Check",
        ["uncheck"] = "Uncheck",
        ["double_click"] = "DoubleClick",
        ["press_key"] = "PressKey",
        ["get_attribute"] = "GetAttribute",
        ["export_file"] = "ExportFile",
        ["hover"] = "SmartHover",
        ["wait_for_modal"] = "WaitForModal",
        ["wait_for_load_state"] = "SmartWaitForLoadState",
        ["switch_to_iframe"] = "SwitchToIframe",
        ["switch_to_main_frame"] = "SwitchToMainFrame",
        // 持久化/AI 步骤可能出现的变体名
        ["type_by_label"] = "TypeByLabel",
        ["type_by_nth"] = "TypeByNth",
        ["type_by_placeholder"] = "TypeByPlaceholder",
        ["type_by_css"] = "TypeByCss",
    };

    /// <summary>把任意形态的工具名归一为 PascalCase 导出名（映射表优先，snake_case 通用转换兜底）。</summary>
    public static string? ResolveToolName(string? toolName)
    {
        if (string.IsNullOrEmpty(toolName)) return null;
        if (_canonicalToPascal.TryGetValue(toolName, out var mapped)) return mapped;
        if (toolName.Contains('_'))
        {
            var parts = toolName.Split('_', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length > 0)
                return string.Concat(parts.Select(p =>
                    char.ToUpperInvariant(p[0]) + p[1..].ToLowerInvariant()));
        }
        return toolName; // 已是 PascalCase（如 AI 固化捕获的真实函数名）
    }

    public static bool IsCore(string? name) => name is not null && Core.Contains(name);

    /// <summary>从全集中选工具：核心集 + 按步骤条件追加（去重、保序）。</summary>
    public static List<AIFunction> Select(IReadOnlyList<AIFunction> all, TestCaseStep? step)
    {
        var picked = all.Where(f => Core.Contains(f.Name)).ToList();

        if (step is not null)
        {
            var wanted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 1. 步骤自身录制的工具 → 其条件族
            if (!string.IsNullOrEmpty(step.ToolName) && _conditional.TryGetValue(step.ToolName, out var byTool))
                wanted.UnionWith(byTool);

            // 2. 动作文本关键词
            var action = step.EditableStepAction ?? "";
            foreach (var (kw, tool) in _actionKeywords)
                if (action.Contains(kw, StringComparison.Ordinal))
                    wanted.Add(tool);

            // 3. 安全阀：步骤录制的工具一定入选——ToolName 是 snake_case 规范名，
            //    必须经 ResolveToolName 归一为 PascalCase 导出名再匹配（否则恒不命中）
            var selfTool = ResolveToolName(step.ToolName);
            if (selfTool is not null)
                wanted.Add(selfTool);

            picked.AddRange(all.Where(f => wanted.Contains(f.Name) && !Core.Contains(f.Name)));
        }

        return picked;
    }
}
