using Core.Models;

namespace ElectricalModule.Services;

/// <summary>
/// 工程表单的宏上下文（`$(PROJECT_NAME)` / `$(DATE_TODAY)` …）构建器。
///
/// ★ 为什么能从 ViewModel 搬出来（2026-11-13 第三期「先拆状态再搬逻辑」）：
///   原 <c>BuildTableMacroContext</c> 直接读 VM 的两个字段（`ActiveProject` / `_currentTab`），
///   于是它"必须"住在 VM 里。把这两个字段**变成参数**之后，它就是纯映射：
///   工程属性表 + 当前图纸 + 工程名 → 字典。没有任何 UI 依赖。
///
/// ★ 键名与前端的 `TABLE_MACRO_LABEL`（`15.table.js`）一一对应，**改这里必须同步改前端**，
///   否则表单占位符会静默留白（用户看到的是 `$(PROJECT_NO)` 原文）。
/// </summary>
public static class TableMacroContextBuilder
{
    /// <summary>
    /// 组装宏上下文。空值一律**不写入**（前端拿不到 key 就保留原占位符，好过写进空白）。
    /// </summary>
    /// <param name="project">当前工程（可为 null：未打开工程时只有日期与工程名兜底）。</param>
    /// <param name="currentPage">当前打开的图纸（可为 null：只要页级宏缺失，工程级宏照常给）。</param>
    /// <param name="projectName">工程名兜底值（VM 侧 ResolveReportProjectName 的结果）。</param>
    public static Dictionary<string, string> Build(
        ElectricalProjectModel? project,
        DiagramTabItem? currentPage,
        string projectName)
    {
        var ctx = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        string Prop(string name)
            => project?.ProjectProperties?.FirstOrDefault(p => p.Name == name)?.Value ?? string.Empty;

        void Put(string key, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value)) ctx[key] = value!.Trim();
        }

        Put("PROJECT_NAME", projectName);
        Put("PROJECT_DESC", Prop("项目描述"));
        Put("PROJECT_NO", Prop("项目编号"));
        Put("PROJECT_TYPE", Prop("模板"));
        Put("AUTHOR", Prop("创建者"));
        Put("PROJECT_MANAGER", Prop("项目负责人"));
        Put("COMPANY", Prop("公司"));
        Put("MANUFACTURER", Prop("公司"));
        Put("INSTALL_SITE", Prop("安装地点"));
        Put("SOURCE_ABBR", Prop("源自"));
        Put("DATE_CREATE", Prop("项目启动"));

        var today = DateTime.Now.ToString("yyyy/MM/dd");
        Put("DATE_EDIT", today);
        Put("DATE_TODAY", today);

        // 页级宏：当前打开的图纸
        if (currentPage is { } tab)
        {
            Put("PAGE_NAME", tab.PageName);
            Put("PAGE_TYPE", tab.PageType);
            Put("HIGH_LEVEL", tab.HigherLevel);
            Put("LOCATION", tab.Location);
            Put("DOC_TYPE", tab.DocType);
            Put("FORM_NAME", tab.TableFormName);
            if (tab.PageIndex > 0) ctx["PAGE_INDEX"] = tab.PageIndex.ToString();
        }

        if (project?.Pages is { Count: > 0 } pages) ctx["PAGE_COUNT"] = pages.Count.ToString();

        return ctx;
    }
}
