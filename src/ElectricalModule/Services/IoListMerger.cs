using System.Text.RegularExpressions;
using Core.Models;

namespace ElectricalModule.Services.Plc;

public enum IoChangeKind { AddressKept, FactChanged, DeviceChanged, ChannelMoved, Renamed, Restored, New, Retired }

public sealed record IoMergeChange(IoChangeKind Kind, IssueSeverity Severity, string Message);

public sealed class IoMergeResult
{
    public IoList Merged { get; init; } = new();
    public List<IoMergeChange> Changes { get; } = new();

    public int Carried { get; set; }
    public int New { get; set; }
    public int Changed { get; set; }
    public int RetiredCount { get; set; }

    public string Summary =>
        $"已沿用 {Carried} 个点位的确认信息；新增 {New} 个；设备/通道/类型变化 {Changed} 个；移除 {RetiredCount} 个。" +
        (Changed + New > 0 ? "新增和变化的点位已标记为未确认，请逐个核对。" : "");

    public List<IoIssue> ToIssues() =>
        Changes.Select(c => new IoIssue(c.Severity, "MERGE_" + c.Kind.ToString().ToUpperInvariant(), c.Message)).ToList();

    internal void Add(IoChangeKind kind, IssueSeverity severity, string message) => Changes.Add(new IoMergeChange(kind, severity, message));
}

/// <summary>
/// 把“新从图纸提取的草稿”与“上次确认过的清单”合并。
///
/// 为什么不能按节点 id 或位号简单匹配：AI 每次重新生成图纸，节点 id 都会变，位号和端子分配也可能变。
/// 稳定的是“物理通道 + 所接设备”，所以按它们的组合逐级匹配，并且只要关键事实变了，就取消“已确认”状态，
/// 让用户重新核对——宁可多确认一次，也不能让过期的确认悄悄带进新程序。
/// </summary>
public static class IoListMerger
{
    private const int MaxRetired = 200;

    public static IoMergeResult Merge(IoList draft, IoList previous)
    {
        var result = new IoMergeResult
        {
            Merged = new IoList
            {
                ProjectName = draft.ProjectName,
                ControllerType = draft.ControllerType,
                TargetPlatform = string.IsNullOrWhiteSpace(previous.TargetPlatform) ? draft.TargetPlatform : previous.TargetPlatform,
                ControlRequirements = string.IsNullOrWhiteSpace(draft.ControlRequirements) ? previous.ControlRequirements : draft.ControlRequirements
            }
        };

        // 只有一个 PLC 模块时，模块位号的变化（PLC1 → PLC_1）不应影响匹配
        var ignoreModule = DistinctModules(draft.Points) <= 1 && DistinctModules(previous.Points.Concat(previous.Retired)) <= 1;
        string Mod(IoPoint p) => ignoreModule ? "" : p.Module.Trim().ToUpperInvariant();
        string Dev(IoPoint p) => NormDevice(p.Device);

        var freeDraft = draft.Points.ToList();
        var freePrev = previous.Points.Select(p => (P: p, Retired: false))
            .Concat(previous.Retired.Select(p => (P: p, Retired: true))).ToList();

        // 逐级匹配：每一级只处理前面没匹配上的
        void Pass(Func<IoPoint, IoPoint, bool> match, bool requireUnique, bool activeOnly,
                  Action<IoPoint, IoPoint, bool> apply)
        {
            foreach (var d in freeDraft.ToList())
            {
                var candidates = freePrev.Where(x => (!activeOnly || !x.Retired) && match(d, x.P))
                                         .OrderBy(x => x.Retired).ToList();
                if (candidates.Count == 0) continue;

                if (requireUnique)
                {
                    // 候选必须是唯一的，并且反过来这个候选也只对应这一个草稿点位，否则宁可当成新点位
                    if (candidates.Count != 1) continue;
                    var only = candidates[0].P;
                    if (freeDraft.Count(o => match(o, only)) != 1) continue;
                }

                var chosen = candidates[0];
                freePrev.Remove(chosen);
                freeDraft.Remove(d);
                apply(d, chosen.P, chosen.Retired);
            }
        }

        // 1. 通道 + 设备都相同：同一个点位
        Pass((d, p) => Mod(d) == Mod(p) && Ch(d) == Ch(p) && Dev(d) == Dev(p),
             requireUnique: false, activeOnly: false, (d, p, retired) => ApplySame(result, d, p, retired));

        // 2. 通道相同、设备变了：同一个物理端子换了设备
        Pass((d, p) => Mod(d) == Mod(p) && Ch(d) == Ch(p) && Dev(d) != Dev(p),
             requireUnique: true, activeOnly: true, (d, p, _) => ApplyDeviceChanged(result, d, p));

        // 3. 设备相同、通道变了：同一个设备改接了别的端子
        Pass((d, p) => Dev(d).Length > 0 && Dev(d) == Dev(p) && d.Direction == p.Direction && Ch(d) != Ch(p),
             requireUnique: true, activeOnly: false, (d, p, retired) => ApplyChannelMoved(result, d, p, retired));

        // 4. 设备位号变了，但角色是唯一的（如全图只有一个急停）：疑似 AI 重新生成时改了位号
        Pass((d, p) => Real(d.Role).Length > 0 && Real(d.Role) == Real(p.Role) && d.Direction == p.Direction,
             requireUnique: true, activeOnly: true, (d, p, _) => ApplyRenamed(result, d, p));

        // 没匹配上的草稿点位：新增
        foreach (var d in freeDraft)
        {
            d.Confirmed = false;
            result.New++;
            if (result.New <= 10)
                result.Add(IoChangeKind.New, IssueSeverity.Info, $"新增点位 {Describe(d)}，需要确认");
        }
        if (result.New > 10)
            result.Add(IoChangeKind.New, IssueSeverity.Info, $"…另有 {result.New - 10} 个新增点位");

        // 没匹配上的旧点位：移出清单但保留历史
        foreach (var (p, retired) in freePrev)
        {
            result.Merged.Retired.Add(p);
            if (retired) continue;                                                // 本来就在历史里，不重复提示

            result.RetiredCount++;
            var safety = p.Confirmed && Real(p.Role) is "EStop" or "Overload";
            result.Add(IoChangeKind.Retired, safety ? IssueSeverity.Warning : IssueSeverity.Info,
                $"{(safety ? "安全相关点位" : "点位")} {Describe(p)} 在新图纸中已不存在：已从清单移除，信息保留在历史中");
        }
        if (result.Merged.Retired.Count > MaxRetired)
            result.Merged.Retired.RemoveRange(0, result.Merged.Retired.Count - MaxRetired);

        foreach (var d in draft.Points) result.Merged.Points.Add(d);
        EnsureUniqueAutoSymbols(result.Merged);
        return result;
    }

    // ───── 各级匹配的合并动作 ─────

    private static void ApplySame(IoMergeResult r, IoPoint d, IoPoint p, bool restored)
    {
        CarryIdentity(d, p);
        var needReview = false;

        // 地址：已确认的沿用（用户可能修正过按通道推算的值，扩展模块尤其如此）
        if (p.Confirmed && p.Address.Length > 0 && d.Address != p.Address)
        {
            r.Add(IoChangeKind.AddressKept, IssueSeverity.Info,
                $"{Describe(d)} 沿用已确认地址 {p.Address}（本次按通道推算为 {d.Address}）");
            d.Address = p.Address;
        }

        // 触点性质、角色、设备类型：图纸里变了就以图纸为准，但必须重新确认
        if (d.Contact.Length == 0) d.Contact = p.Contact;
        else if (p.Contact.Length > 0 && d.Contact != p.Contact)
        {
            needReview = true;
            r.Add(IoChangeKind.FactChanged, IssueSeverity.Warning, $"{Describe(d)} 触点性质由 {p.Contact} 变为 {d.Contact}（图纸已修改）");
        }

        if (Real(d.Role).Length == 0) d.Role = p.Role;
        else if (Real(p.Role).Length > 0 && Real(d.Role) != Real(p.Role))
        {
            needReview = true;
            r.Add(IoChangeKind.FactChanged, IssueSeverity.Warning, $"{Describe(d)} 角色由 {p.Role} 变为 {d.Role}（图纸已修改）");
        }

        if (p.DeviceType.Length > 0 && d.DeviceType.Length > 0 && d.DeviceType != p.DeviceType)
        {
            needReview = true;
            r.Add(IoChangeKind.FactChanged, IssueSeverity.Warning, $"{Describe(d)} 设备类型由 {p.DeviceType} 变为 {d.DeviceType}（图纸已修改）");
        }

        d.Confirmed = p.Confirmed && !needReview;
        if (d.Confirmed) d.Note = "";
        if (needReview) r.Changed++; else r.Carried++;

        if (restored)
            r.Add(IoChangeKind.Restored, IssueSeverity.Info, $"已恢复之前移除的点位 {Describe(d)}");
    }

    private static void ApplyDeviceChanged(IoMergeResult r, IoPoint d, IoPoint p)
    {
        d.Enabled = p.Enabled;
        if (p.Confirmed && p.Address.Length > 0) d.Address = p.Address;           // 同一个通道，物理地址不变
        d.Confirmed = false;                                                      // 符号名、说明属于旧设备，不沿用

        r.Changed++;
        r.Add(IoChangeKind.DeviceChanged, IssueSeverity.Warning,
            $"{d.Channel}（{d.Address}）的设备由 {p.Device} 改为 {d.Device}：符号名和说明已按新设备重新生成，请重新确认");
    }

    private static void ApplyChannelMoved(IoMergeResult r, IoPoint d, IoPoint p, bool retired)
    {
        CarryIdentity(d, p);                                                      // 符号名、说明跟着设备走
        d.Confirmed = false;                                                      // 地址是按新通道推算的，必须重新核对

        r.Changed++;
        r.Add(IoChangeKind.ChannelMoved, IssueSeverity.Warning,
            $"{d.Device} 由 {p.Channel}（{p.Address}）改接 {d.Channel}（按通道推算 {d.Address}）：请对照硬件组态确认地址");
        if (retired) r.Add(IoChangeKind.Restored, IssueSeverity.Info, $"{d.Device} 的信息来自之前移除的点位");
    }

    private static void ApplyRenamed(IoMergeResult r, IoPoint d, IoPoint p)
    {
        CarryIdentity(d, p);
        if (Ch(d) == Ch(p) && p.Confirmed && p.Address.Length > 0) d.Address = p.Address;
        d.Confirmed = false;

        r.Changed++;
        r.Add(IoChangeKind.Renamed, IssueSeverity.Warning,
            $"疑似同一设备改了位号：{p.Device} → {d.Device}（角色都是 {Real(d.Role)}），已沿用符号名和说明，请确认是同一个设备");
    }

    // ───── 工具 ─────

    private static string Ch(IoPoint p) => p.Channel.Trim().ToUpperInvariant();

    private static void CarryIdentity(IoPoint d, IoPoint p)
    {
        d.Enabled = p.Enabled;
        if (p.Symbol.Length > 0) d.Assign(p.Symbol, p.NameSource);                // 沿用旧符号名，避免每次重新生成都改名
        if (p.Comment.Length > 0) d.Comment = p.Comment;
    }

    private static string Real(string role) => role == "Other" ? "" : role;

    private static string Describe(IoPoint p)
        => $"{(p.Channel.Length > 0 ? p.Channel : p.Address)}（{(p.Device.Length > 0 ? p.Device : "未知设备")}，{p.Address}）";

    /// <summary>设备位号可能是 "SB1(停止)" 之类：只取开头的英文数字部分比较，忽略大小写。</summary>
    private static string NormDevice(string? s)
    {
        var text = (s ?? "").Trim();
        var m = Regex.Match(text, @"[A-Za-z][A-Za-z0-9]*");
        return (m.Success ? m.Value : text).ToUpperInvariant();
    }

    private static int DistinctModules(IEnumerable<IoPoint> points)
        => points.Select(p => p.Module.Trim()).Where(m => m.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Count();

    /// <summary>沿用旧符号名后，新增点位自动起的名字可能与之重复：只调整“自动起名”的那些。</summary>
    private static void EnsureUniqueAutoSymbols(IoList list)
    {
        var used = new HashSet<string>(
            list.Points.Where(p => p.NameSource != IoNameSource.Auto && p.Symbol.Length > 0).Select(p => p.Symbol),
            StringComparer.OrdinalIgnoreCase);

        foreach (var p in list.Points.Where(p => p.NameSource == IoNameSource.Auto && p.Symbol.Length > 0))
        {
            var baseName = p.Symbol;
            var name = baseName;
            for (int n = 2; !used.Add(name); n++) name = $"{baseName}_{n}";
            if (name != p.Symbol) p.Assign(name, IoNameSource.Auto);
        }
    }
}
