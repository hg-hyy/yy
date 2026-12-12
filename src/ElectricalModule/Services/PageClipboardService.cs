using Core.Models;
using System.Text.Json;

namespace ElectricalModule.Services;

/// <summary>
/// 图纸剪贴板条目：深拷贝的图纸 + 来源信息（进程内剪贴板，不污染系统剪贴板）。
/// </summary>
public sealed class PageClipboardItem
{
    /// <summary>图纸深拷贝（与源工程页对象完全独立，改源不影响剪贴板）。</summary>
    public required DiagramTabItem Page { get; init; }

    /// <summary>来源工程名（右键菜单「粘贴（来自 XXX）」用）。</summary>
    public string SourceProjectName { get; init; } = "";

    /// <summary>来源页 Id（剪切语义：粘贴成功后按此 Id 从归属工程移除原页）。</summary>
    public string SourcePageId { get; init; } = "";

    /// <summary>是否剪切（粘贴成功后移除原页）。</summary>
    public bool IsCut { get; init; }

    public DateTime CopiedAt { get; init; } = DateTime.Now;
}

/// <summary>
/// ★ 2026-10-25 图纸剪贴板服务（工程树「复制/剪切/粘贴图纸」，支持**跨工程**）。
///
/// 历史实现的三个硬伤（本类 + VM 侧改写一并根治）：
///   ① 剪贴板存**活引用**（_copiedPageTab = node.TargetPage）—— 源页随后被改名/删除/换血，
///      剪贴板里的"页"会跟着变，甚至变成悬挂引用；
///   ② 粘贴走 RegisterTabToActiveProject —— 一律挂到 **ActiveProject**，
///      用户在 B 工程节点上右键粘贴，页却进了 A 工程（跨工程粘贴名不副实）；
///   ③ 粘贴后不落盘 —— 重启即丢。
///
/// 本类只放纯函数（深拷贝 + 归属解析），便于单测；VM 负责命令/状态/落盘。
/// </summary>
public static class PageClipboardService
{
    /// <summary>
    /// 深拷贝一张图纸（JsonSerializer 往返）。派生页拿到全新 Id，
    /// 并清掉瞬态标志（IsDirty/IsSelected）—— 粘贴出来的页必须是"干净未选中"的新页。
    /// </summary>
    public static DiagramTabItem CloneForPaste(DiagramTabItem source)
    {
        var json = JsonSerializer.Serialize(source);
        var clone = JsonSerializer.Deserialize<DiagramTabItem>(json)
                    ?? throw new InvalidOperationException("图纸克隆失败：序列化往返返回 null");
        clone.Id = Guid.NewGuid().ToString("N");
        clone.IsDirty = false;
        clone.IsSelected = false;
        return clone;
    }

    /// <summary>
    /// 解析树节点所属的工程：沿 Parent 链向上找到 Project 节点，再按工程名匹配工作区。
    /// 节点本身就是 Project 时直接匹配。找不到返回 null（调用方回落 ActiveProject）。
    /// </summary>
    public static ElectricalProjectModel? ResolveOwnerProject(
        ProjectTreeNode? node, IEnumerable<ElectricalProjectModel> workspaceProjects)
    {
        if (node == null) return null;
        var projects = workspaceProjects.ToList();

        // 节点本身就是工程根
        if (node.NodeType == "Project")
            return projects.FirstOrDefault(p =>
                p.ProjectName.Equals(node.Name, StringComparison.OrdinalIgnoreCase));

        // 沿 Parent 链向上找工程根（页 / 分组节点都走这条）
        for (var cur = node.Parent; cur != null; cur = cur.Parent)
        {
            if (cur.NodeType != "Project") continue;
            return projects.FirstOrDefault(p =>
                p.ProjectName.Equals(cur.Name, StringComparison.OrdinalIgnoreCase));
        }
        return null;
    }

    /// <summary>
    /// 目标工程内是否已有同名标题（用于决定是否加"_副本"后缀，避免同工程内两个同名页）。
    /// </summary>
    public static bool HasSameTitle(ElectricalProjectModel project, string title) =>
        project.Pages.Any(p => p.Title.Equals(title, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 分配不冲突的页码：源页页码在目标工程没人用就保留（保持交叉引用语义），
    /// 否则取目标工程最大页码 +1。
    /// </summary>
    public static int ResolvePageIndex(ElectricalProjectModel target, int sourceIndex)
    {
        var used = target.Pages.Select(p => p.PageIndex).ToHashSet();
        if (!used.Contains(sourceIndex)) return sourceIndex;
        return (target.Pages.Count == 0 ? 0 : target.Pages.Max(p => p.PageIndex)) + 1;
    }
}
