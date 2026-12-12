using Core.Helpers;
using Core.Services;
using Microsoft.Extensions.AI;
using System.ComponentModel;
using System.Text;

namespace Agent.Tools;

/// <summary>
/// 文件历史工具：<c>ListFileHistory</c> / <c>RestoreFileVersion</c>（2026-12-08，G9）。
///
/// <para><b>为什么需要给模型自己用</b>：AI 改坏文件之后，最自然的修复路径是"让它自己退回去"，
/// 而不是让用户去磁盘上找备份。这两个工具把 <see cref="FileHistory"/> 的能力暴露给它。</para>
///
/// <para><b>★ 路径口径</b>：接受"相对数据根的路径"或"数据根内的绝对路径"。
/// 之所以不要求绝对路径：模型手里的信息是 `create_file` 的 `category + 文件名`，
/// 完整绝对路径它未必知道。留空 <c>path</c> 则列出最近被改过的文件，让它先发现再决定。</para>
///
/// <para><b>★ 回退是写操作</b>：会真的改文件内容，所以在装配期包了审批
/// （见 <c>AgentFactory</c> 的 <c>Approve(...)</c>）。只读的 <c>ListFileHistory</c> 不包。</para>
/// </summary>
public sealed class FileHistoryTools
{
    /// <summary>导出为可注册到 Agent 的函数集合。</summary>
    public IEnumerable<AIFunction> AsFunctions()
    {
        yield return AIFunctionFactory.Create(ListFileHistory);
        yield return AIFunctionFactory.Create(RestoreFileVersion);
        yield return AIFunctionFactory.Create(ListSessionChanges);
        yield return AIFunctionFactory.Create(RestoreSessionChanges);
    }

    [Description(
        "查看文件的历史版本。系统在**每次覆盖写之前**都会自动留底，所以改坏了可以回退。" +
        "不带 path = 列出最近被改过的文件（先看这个，再决定回退哪个）；带 path = 列出该文件的全部版本。")]
    public string ListFileHistory(
        [Description("文件路径（相对数据根或数据根内的绝对路径）；留空 = 列出最近被改过的文件")] string? path = null,
        [Description("最多返回多少条，默认 20，上限 100")] int max = 20)
    {
        var limit = max <= 0 ? 20 : Math.Min(max, 100);

        try
        {
            if (string.IsNullOrWhiteSpace(path))
                return RenderRecent(limit);

            if (ResolvePath(path) is not { } full) return RejectPath(path);

            var versions = FileHistory.List(full);
            if (versions.Count == 0)
                return $"这个文件没有历史版本：{path}\n"
                     + "（可能它从没被覆盖写过，或者改动发生在留底机制上线之前。）";

            var sb = new StringBuilder($"{Relative(full)} 的历史版本（{versions.Count} 个，新的在前）：\n");
            foreach (var v in versions.Take(limit))
            {
                sb.AppendLine($"  [{v.Id}] {v.At:MM-dd HH:mm:ss}"
                              + (v.Existed ? $"  {v.Size} 字节" : "  （这次是新建，回退=删除）")
                              + (string.IsNullOrWhiteSpace(v.Note) ? "" : $"  · {v.Note}"));
            }
            sb.AppendLine("\n要恢复某个版本：RestoreFileVersion(path, versionId)。");
            return sb.ToString();
        }
        catch (Exception ex)
        {
            return $"读取文件历史失败：{ex.Message}";
        }
    }

    [Description(
        "把文件回退到某个历史版本。★ 这会**改变文件内容**（写操作，需要审批）。" +
        "回退之前系统会先把当前内容再留一份底，所以回退本身也可以撤销。" +
        "如果这个文件在你选的版本之后被**别的会话**改过，会返回冲突并拒绝覆盖；" +
        "确认要覆盖（用户已明确同意）时，带 force=true 再调一次。")]
    public string RestoreFileVersion(
        [Description("文件路径（相对数据根或数据根内的绝对路径）")] string path,
        [Description("版本号，从 ListFileHistory 返回的方括号里取")] string versionId,
        [Description("是否覆盖其它会话在此期间对该文件的改动；默认 false（先报告冲突）")] bool force = false)
    {
        if (string.IsNullOrWhiteSpace(path)) return "path 不能为空。";
        if (string.IsNullOrWhiteSpace(versionId)) return "versionId 不能为空（先调 ListFileHistory 看有哪些版本）。";

        if (ResolvePath(path) is not { } full) return RejectPath(path);

        var ok = FileHistory.Restore(full, versionId.Trim(), force, out var message, out var conflict);
        if (ok) return "✓ " + message;

        // 冲突要单独回给模型：它需要把"覆盖了谁的改动"讲清楚，再决定要不要 force
        if (conflict is not null)
            return "✗ " + message + "\n"
                 + $"冲突来源：会话 {conflict.LatestSession ?? "（未知）"}，{conflict.LatestAt:MM-dd HH:mm:ss}，版本 {conflict.LatestSnapshotId}。";

        return "✗ " + message;
    }

    [Description(
        "列出**本次会话**改过的所有文件（系统每次覆盖写之前都会留底）。" +
        "留空 sessionId = 当前会话。先调它看清楚要退哪些，再决定要不要批量回退。")]
    public string ListSessionChanges(
        [Description("会话 id；留空 = 当前会话")] string? sessionId = null)
    {
        var changes = FileHistory.ListSession(sessionId);
        if (changes.Count == 0)
            return "当前会话没有可回退的文件改动。\n"
                 + "（如果不在会话作用域内，可以显式传 sessionId；历史版本列表见 ListFileHistory()。）";

        var sb = new StringBuilder($"本次会话改过 {changes.Count} 个文件（回退＝退到本会话动手之前）：\n");
        foreach (var c in changes)
        {
            // ★ 先标出"被别的会话改过"的文件：批量回退默认会跳过它们，用户应当提前知道
            var conflict = FileHistory.DetectConflict(c.Path, c.FirstSnapshotId);
            sb.AppendLine($"  {Relative(c.Path)}  ·  {c.FirstAt:MM-dd HH:mm:ss}"
                          + (c.Created ? "  （本次新建，回退=删除）" : $"  ·  {c.Versions} 个版本")
                          + (conflict is null ? "" : "  ⚠ 之后被别的会话改过（批量回退会跳过）"));
        }

        sb.AppendLine("\n一键退回：RestoreSessionChanges()。"
                      + "★ 被别的会话改过的文件默认**不覆盖**，会单独列出来；确认覆盖再带 force=true。");
        return sb.ToString();
    }

    [Description(
        "把**本次会话**改过的所有文件一次性退回到会话动手之前。★ 会改变文件内容（写操作，需要审批）。" +
        "每个文件回退前都会再留一份底，所以这批回退本身也能撤销。" +
        "默认**跳过**那些之后被别的会话改过的文件（冲突会单独列出）；" +
        "用户明确同意覆盖时带 force=true。")]
    public string RestoreSessionChanges(
        [Description("会话 id；留空 = 当前会话")] string? sessionId = null,
        [Description("是否覆盖其它会话在此期间对这些文件的改动；默认 false（跳过并报告冲突）")] bool force = false)
    {
        var result = FileHistory.RestoreSession(sessionId, force);

        var sb = new StringBuilder(result.Restored == 0
            ? "✗ 没有文件被回退。"
            : $"✓ 已回退 {result.Restored} 个文件到本次会话动手之前。");

        if (result.Conflicts.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"⚠ {result.Conflicts.Count} 个文件在你选中的版本之后被**别的会话**改过，已跳过（没有覆盖）：");
            foreach (var c in result.Conflicts)
                sb.AppendLine($"  {Relative(c.Path)}  ·  {c.Conflict.Detail}");

            if (!force)
                sb.AppendLine("确认要连这些改动一起覆盖，再调 RestoreSessionChanges(force=true)（覆盖前仍会留底）。");
        }

        foreach (var error in result.Errors) sb.AppendLine("  ✗ " + error);
        if (result.Restored > 0)
            sb.AppendLine("\n（每个回退都已留底：ListFileHistory(path) 可以再退回来。）");

        return sb.ToString();
    }

    // ── 内部 ──────────────────────────────────────────────────────────────

    /// <summary>列出最近被改过的文件（按最新一次留底的时间倒序）。</summary>
    private static string RenderRecent(int limit)
    {
        var root = FileHistory.Root;
        if (!Directory.Exists(root))
            return "还没有任何文件历史（留底机制在每次覆盖写时自动工作）。";

        var latest = new Dictionary<string, FileHistory.Snapshot>(StringComparer.OrdinalIgnoreCase);

        foreach (var dir in Directory.GetDirectories(root))
        {
            var meta = Path.Combine(dir, "meta.json");
            if (!File.Exists(meta)) continue;

            FileHistory.Snapshot? snapshot;
            try
            {
                snapshot = System.Text.Json.JsonSerializer.Deserialize<FileHistory.Snapshot>(
                    File.ReadAllText(meta));
            }
            catch { continue; }

            if (snapshot is null || string.IsNullOrWhiteSpace(snapshot.Path)) continue;
            snapshot.Id = Path.GetFileName(dir);

            // 目录名以时间戳开头 ⇒ 字符串比较即可判新旧
            if (!latest.TryGetValue(snapshot.Path, out var existing) ||
                string.CompareOrdinal(snapshot.Id, existing.Id) > 0)
                latest[snapshot.Path] = snapshot;
        }

        if (latest.Count == 0) return "还没有任何文件历史。";

        var sb = new StringBuilder($"最近被改过的文件（{latest.Count} 个，新的在前）：\n");
        foreach (var snapshot in latest.Values
                     .OrderByDescending(s => s.Id, StringComparer.Ordinal)
                     .Take(limit))
        {
            sb.AppendLine($"  {Relative(snapshot.Path)}  ·  {snapshot.At:MM-dd HH:mm:ss}"
                          + (snapshot.Existed ? "" : "  （新建）"));
        }

        sb.AppendLine("\n看某个文件的全部版本：ListFileHistory(path)；回退：RestoreFileVersion(path, versionId)。");
        return sb.ToString();
    }

    /// <summary>
    /// 解析成绝对路径并保证落在数据根内。
    /// <para>★ 历史里存的是绝对路径，但模型手里通常只有相对路径 —— 两种都收。
    /// 越界一律拒（与 MCP 工具同一套判据：参数是模型填的，会被诱导）。</para>
    /// </summary>
    private static string? ResolvePath(string? path)
    {
        try
        {
            var root = Path.GetFullPath(DataRoot.Resolve());
            var trimmed = (path ?? "").Trim();
            if (trimmed.Length == 0) return null;

            var full = Path.IsPathRooted(trimmed)
                ? Path.GetFullPath(trimmed)
                : Path.GetFullPath(Path.Combine(root, trimmed.TrimStart('/', '\\')));

            var rootWithSep = root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!full.Equals(root, StringComparison.OrdinalIgnoreCase) &&
                !full.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
                return null;

            return full;
        }
        catch { return null; }
    }

    private static string RejectPath(string? path)
        => $"拒绝访问：路径必须在数据根内（收到：{path}）。可以先用 ListFileHistory() 看有哪些文件被改过。";

    private static string Relative(string absolute)
    {
        try
        {
            var rel = Path.GetRelativePath(Path.GetFullPath(DataRoot.Resolve()), absolute);
            return rel == "." ? "/" : rel.Replace('\\', '/');
        }
        catch { return absolute; }
    }
}
