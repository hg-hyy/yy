using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Core.Helpers;

/// <summary>
/// 文件级检查点（2026-12-08，G9）：**每次覆盖写之前**把原内容留一份，可回退。
///
/// <para><b>要解决的</b>：`create_file` / `WriteJsonFile` / 写脚本三处都是
/// <c>File.WriteAllText</c> —— 直接覆盖，零备份。AI 改坏一个已存在的文件，
/// 原内容就永久没了，用户只能靠记忆或 git 手工恢复（而很多产品目录根本不是 git 仓库）。</para>
///
/// <para><b>为什么不做 git worktree</b>（原文档的建议）：worktree 只对 git 仓库有效，
/// 而 `<数据根>/Workspaces/<工作区>/<产品>/<版本>/` 下大量目录没有 `.git`；
/// 更麻烦的是切 worktree 会**改变路径**，模型看到的路径和用户看到的不是同一个 ——
/// 那是拿"路径一致性"换"可回退"，得不偿失。通用备份能覆盖所有写盘点，且不改任何路径。</para>
///
/// <para><b>存储布局</b>（每个检查点一个独立目录，**无共享索引**）：</para>
/// <code>
/// &lt;数据根&gt;/file-history/20261208-073000-123_a1b2/
///     meta.json      { path, session, at, existed, size, note }
///     content.bak    原内容（existed=false 时没有这个文件）
/// </code>
/// <para>不用全局 index.json 的理由：多会话并发写同一份索引要加锁 + 重试 + 冲突合并，
/// 而"一次会话写几十个文件"的量级下，扫目录读几十个小 json 完全够用。少一个共享可变状态，
/// 就少一类"并发下丢记录"的 bug。</para>
/// </summary>
public static class FileHistory
{
    /// <summary>单个文件最多留几个历史版本（超出按时间淘汰最旧的）。</summary>
    public const int DefaultKeepPerFile = 10;

    /// <summary>超过这个大小的文件不备份（备份会吃磁盘，而这类文件通常是导出物/二进制）。</summary>
    public const long MaxBackupBytes = 20L * 1024 * 1024;

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>历史根目录。跟着数据根走（迁移/便携模式都不用特殊处理）。</summary>
    public static string Root => Path.Combine(Services.DataRoot.Resolve(), "file-history");

    /// <summary>一个历史版本。</summary>
    public sealed class Snapshot
    {
        [JsonPropertyName("id")] public string Id { get; set; } = "";
        /// <summary>被备份文件的**绝对路径**（回退时用它写回）。</summary>
        [JsonPropertyName("path")] public string Path { get; set; } = "";
        [JsonPropertyName("session")] public string? SessionId { get; set; }
        [JsonPropertyName("at")] public DateTimeOffset At { get; set; }
        /// <summary>备份时文件是否存在。false = 这次是"新建"，回退等于删掉它。</summary>
        [JsonPropertyName("existed")] public bool Existed { get; set; }
        [JsonPropertyName("size")] public long Size { get; set; }
        [JsonPropertyName("note")] public string? Note { get; set; }
    }

    /// <summary>
    /// 写盘**之前**调用：把现有内容备份一份。返回快照 id；不该备份/失败时返回 <c>null</c>。
    ///
    /// <para><b>绝不抛</b>：它跑在每一次写盘的路径上，备份失败最多让"这次改不可回退"，
    /// 不该让用户的写入本身失败。</para>
    /// </summary>
    public static string? Capture(string absolutePath, string? sessionId = null, string? note = null)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(absolutePath)) return null;

            // ★★★ 会话 id 统一兜底（2026-12-08 强化）：`BuiltinTools` 是静态类，
            //   早先两处 Capture 只能传 null ⇒ 所有备份的 session 字段恒空，
            //   "按会话回退"根本无从谈起。AgentSessionScope.Effective 是
            //   AsyncLocal + 全局委托兜底，在工具调用栈里就能读到，不必改调用方。
            sessionId = string.IsNullOrWhiteSpace(sessionId)
                ? Core.Models.AgentSessionScope.Effective
                : sessionId;

            var full = Path.GetFullPath(absolutePath);
            var exists = File.Exists(full);

            var size = 0L;
            if (exists)
            {
                var info = new FileInfo(full);
                size = info.Length;

                // 太大的不备份：这类文件基本是导出物/二进制，回退需求低而磁盘代价高
                if (size > MaxBackupBytes) return null;
            }

            var id = DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss-fff")
                     + "_" + Guid.NewGuid().ToString("N")[..6];
            var dir = Path.Combine(Root, id);
            Directory.CreateDirectory(dir);

            var snapshot = new Snapshot
            {
                Id = id,
                Path = full,
                SessionId = sessionId,
                At = DateTimeOffset.Now,
                Existed = exists,
                Size = size,
                Note = note,
            };

            // 先写内容再写 meta：反过来的话，meta 存在但 content.bak 缺失会被读成"空文件"
            if (exists) File.Copy(full, Path.Combine(dir, "content.bak"), overwrite: true);

            File.WriteAllText(Path.Combine(dir, "meta.json"),
                JsonSerializer.Serialize(snapshot, Json), new UTF8Encoding(false));

            return id;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>某个文件的历史版本，**新的在前**。</summary>
    public static IReadOnlyList<Snapshot> List(string absolutePath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(absolutePath)) return Array.Empty<Snapshot>();
            var index = LoadIndex();
            return index.TryGetValue(Path.GetFullPath(absolutePath), out var list)
                ? list
                : Array.Empty<Snapshot>();
        }
        catch { return Array.Empty<Snapshot>(); }
    }

    /// <summary>
    /// 一次扫盘把所有快照按**文件路径**分组（每组新的在前）。
    ///
    /// <para>★ 2026-12-09（G9 冲突预检）：冲突检测与批量回退都要"这个文件的全部版本"，
    /// 逐文件调 <see cref="List"/> 会变成 O(文件数 × 快照总数)。这里一次扫完复用。</para>
    /// </summary>
    private static Dictionary<string, List<Snapshot>> LoadIndex()
    {
        var byPath = new Dictionary<string, List<Snapshot>>(StringComparer.OrdinalIgnoreCase);

        try
        {
            if (!Directory.Exists(Root)) return byPath;

            foreach (var dir in Directory.GetDirectories(Root))
            {
                var meta = Path.Combine(dir, "meta.json");
                if (!File.Exists(meta)) continue;

                Snapshot? snapshot;
                try { snapshot = JsonSerializer.Deserialize<Snapshot>(File.ReadAllText(meta), Json); }
                catch { continue; }

                if (snapshot is null || string.IsNullOrWhiteSpace(snapshot.Path)) continue;

                // 目录名以时间戳开头 ⇒ 按名字倒序就是按时间倒序
                snapshot.Id = Path.GetFileName(dir);

                if (!byPath.TryGetValue(snapshot.Path, out var list))
                    byPath[snapshot.Path] = list = new();

                list.Add(snapshot);
            }

            foreach (var list in byPath.Values)
                list.Sort((x, y) => string.CompareOrdinal(y.Id, x.Id));
        }
        catch { /* 扫不出来就返回已收集的 */ }

        return byPath;
    }

    // ── 跨会话冲突预检（2026-12-09，G9 余项）────────────────────────────

    /// <summary>
    /// 一次回退的**跨会话冲突**。
    ///
    /// <para><b>它解决的具体问题</b>：会话 A 改坏文件后点"批量回退"，而会话 B（或另一个窗口、
    /// 另一个 AgentHost 进程）在这期间也改过同一个文件 —— 旧实现直接覆盖，B 的改动只剩一份
    /// 备份，"谁覆盖了谁"要事后翻历史才能发现。现在回退前先比对**快照证据**：
    /// 目标版本之后若有别的会话留下的更新快照，就判为冲突，默认不动文件。</para>
    ///
    /// <para><b>判据只认留底证据</b>：检测范围是"经 FileHistory 留过底的写"。
    /// 编辑器手改、git checkout、shell 直接写不会产生快照，这里检测不到 ——
    /// 没有证据就不能假装有（宁可漏报，也不要用 mtime 猜出一堆假冲突）。</para>
    /// </summary>
    public sealed class Conflict
    {
        /// <summary>目前只有 <c>other-session</c>（保留字段以便将来加 out-of-band 检测）。</summary>
        [JsonPropertyName("kind")] public string Kind { get; set; } = "other-session";

        /// <summary>人读说明（直接给用户/模型看）。</summary>
        [JsonPropertyName("detail")] public string Detail { get; set; } = "";

        /// <summary>冲突来源：目标版本之后、属于别的会话的那个快照。</summary>
        [JsonPropertyName("latestSnapshotId")] public string? LatestSnapshotId { get; set; }

        [JsonPropertyName("latestSession")] public string? LatestSession { get; set; }

        [JsonPropertyName("latestAt")] public DateTimeOffset? LatestAt { get; set; }
    }

    /// <summary>
    /// 判断"回退到 <paramref name="snapshotId"/> 会不会覆盖别的会话的改动"。
    /// 返回 <c>null</c> = 没有冲突（含"找不到目标版本"，那种情况由 <see cref="Restore"/> 报错）。
    /// </summary>
    public static Conflict? DetectConflict(string absolutePath, string snapshotId)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(absolutePath) || string.IsNullOrWhiteSpace(snapshotId)) return null;

            var full = Path.GetFullPath(absolutePath);
            var index = LoadIndex();
            index.TryGetValue(full, out var versions);

            var target = versions?.FirstOrDefault(v =>
                string.Equals(v.Id, snapshotId.Trim(), StringComparison.Ordinal));

            return target is null ? null : DetectConflictCore(target, versions);
        }
        catch { return null; }
    }

    /// <summary>
    /// 冲突判据本体（纯逻辑，便于测试）：目标版本**之后**、且属于**别的会话**的最新快照。
    ///
    /// <para>同一会话内的更新版本不算冲突 —— 那正是"回退到自己之前的某个版本"的正常用法。</para>
    /// </summary>
    private static Conflict? DetectConflictCore(Snapshot target, IReadOnlyList<Snapshot>? versions)
    {
        if (versions is null || versions.Count == 0) return null;

        Snapshot? newestOther = null;

        foreach (var version in versions)
        {
            // 不新于目标 ⇒ 发生在目标版本之前，回退它不会覆盖任何东西
            if (string.CompareOrdinal(version.Id, target.Id) <= 0) continue;

            // 同一会话的后续版本：正常（自己改完再退回自己）
            if (string.Equals(version.SessionId, target.SessionId, StringComparison.Ordinal)) continue;

            if (newestOther is null || string.CompareOrdinal(version.Id, newestOther.Id) > 0)
                newestOther = version;
        }

        if (newestOther is null) return null;

        var who = string.IsNullOrWhiteSpace(newestOther.SessionId)
            ? "另一个会话（未记录 id）"
            : $"会话 {ShortId(newestOther.SessionId!)}";

        return new Conflict
        {
            Kind = "other-session",
            LatestSnapshotId = newestOther.Id,
            LatestSession = newestOther.SessionId,
            LatestAt = newestOther.At,
            Detail = $"这个文件在你选中的版本（{target.At:MM-dd HH:mm:ss}）之后被{who}改过"
                     + $"（{newestOther.At:MM-dd HH:mm:ss}，版本 {newestOther.Id}）",
        };
    }

    private static string ShortId(string id)
        => id.Length <= 8 ? id : id[..8] + "…";

    /// <summary>
    /// 回退到某个版本（<b>不覆盖跨会话冲突</b>）。
    ///
    /// <para>★ <b>回退本身也是写操作，所以先 Capture 当前内容</b> —— 否则"回退错了"
    /// 就变成新的不可撤销事故，用户点两次就彻底丢了。</para>
    ///
    /// <para>★ 2026-12-09（G9）：目标版本之后若有**别的会话**改过这个文件，默认拒绝并说明理由；
    /// 要覆盖必须显式 <c>force: true</c>。</para>
    /// </summary>
    public static bool Restore(string absolutePath, string snapshotId, out string message)
        => Restore(absolutePath, snapshotId, force: false, out message, out _);

    /// <inheritdoc cref="Restore(string, string, out string)"/>
    public static bool Restore(string absolutePath, string snapshotId, bool force, out string message)
        => Restore(absolutePath, snapshotId, force, out message, out _);

    /// <summary>带冲突结论的重载：调用方要展示"被谁改过"时用它。</summary>
    public static bool Restore(
        string absolutePath, string snapshotId, bool force, out string message, out Conflict? conflict)
        => RestoreCore(absolutePath, snapshotId, force, LoadIndex(), out message, out conflict);

    /// <summary>
    /// 回退本体。<paramref name="index"/> 由调用方给：批量回退时只扫一次盘，
    /// 否则 N 个文件各扫一遍 = O(N × 快照总数)。
    /// </summary>
    private static bool RestoreCore(
        string absolutePath,
        string snapshotId,
        bool force,
        IReadOnlyDictionary<string, List<Snapshot>> index,
        out string message,
        out Conflict? conflict)
    {
        conflict = null;
        message = "";

        try
        {
            if (string.IsNullOrWhiteSpace(absolutePath) || string.IsNullOrWhiteSpace(snapshotId))
            {
                message = "路径与版本号都不能为空。";
                return false;
            }

            var full = Path.GetFullPath(absolutePath);
            var id = snapshotId.Trim();
            var dir = Path.Combine(Root, id);
            var meta = Path.Combine(dir, "meta.json");

            if (!File.Exists(meta))
            {
                message = $"找不到这个版本：{snapshotId}";
                return false;
            }

            var snapshot = JsonSerializer.Deserialize<Snapshot>(File.ReadAllText(meta), Json);
            if (snapshot is null)
            {
                message = "版本元数据损坏，无法回退。";
                return false;
            }

            // ★ 防"用 A 文件的版本覆盖 B 文件"：版本里的 path 必须与请求的一致
            if (!string.Equals(snapshot.Path, full, StringComparison.OrdinalIgnoreCase))
            {
                message = $"版本不匹配：这个版本属于 {snapshot.Path}，不是 {full}。";
                return false;
            }

            // ★ 2026-12-09（G9 冲突预检）：先把"有没有别的会话在这个版本之后动过"判掉。
            //   放在 Capture 之前——被拒的回退不该在历史里留下任何记录。
            snapshot.Id = id;
            index.TryGetValue(full, out var versions);
            conflict = DetectConflictCore(snapshot, versions);

            if (conflict is not null && !force)
            {
                message = $"✗ 检测到跨会话冲突：{conflict.Detail}。\n" +
                          "直接回退会覆盖那次改动（当前内容会先留底，不是永久丢失）。\n" +
                          "确认要覆盖请用 force=true 重试。";
                return false;
            }

            // ★ 回退前先留底，否则回退本身不可撤销
            Capture(full, snapshot.SessionId, $"回退到 {snapshotId} 之前");

            var overwritten = conflict is null ? "" : "（已覆盖另一个会话的改动，覆盖前已留底）";

            if (!snapshot.Existed)
            {
                // 备份时文件还不存在 ⇒ 这次"回退"等于撤销新建
                if (File.Exists(full))
                {
                    File.Delete(full);
                    message = $"已撤销新建：{Path.GetFileName(full)} 已删除。{overwritten}";
                }
                else
                {
                    message = "文件本来就不存在，无需撤销。";
                }
                return true;
            }

            var backup = Path.Combine(dir, "content.bak");
            if (!File.Exists(backup))
            {
                message = "版本内容缺失（content.bak 不在），无法回退。";
                return false;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.Copy(backup, full, overwrite: true);

            message = $"已回退：{Path.GetFileName(full)} ← {snapshot.At:MM-dd HH:mm:ss} 的版本（{snapshot.Size} 字节）{overwritten}";
            return true;
        }
        catch (Exception ex)
        {
            message = $"回退失败：{ex.Message}";
            return false;
        }
    }

    // ── 会话级回退（2026-12-08 强化）──────────────────────────────────────

    /// <summary>一次会话对某个文件的改动摘要。</summary>
    public sealed class SessionFileSummary
    {
        [JsonPropertyName("path")] public string Path { get; set; } = "";
        /// <summary>该会话对这个文件的**最早**快照 id —— 回退就退到它。</summary>
        [JsonPropertyName("firstSnapshotId")] public string FirstSnapshotId { get; set; } = "";
        [JsonPropertyName("firstAt")] public DateTimeOffset FirstAt { get; set; }
        /// <summary>最早快照时文件不存在 ⇒ 这次会话新建了它，回退等于删除。</summary>
        [JsonPropertyName("created")] public bool Created { get; set; }
        [JsonPropertyName("versions")] public int Versions { get; set; }
    }

    /// <summary>
    /// 列出某次会话改过的文件：每个文件只保留**最早**的那个快照（＝会话动手之前的状态）。
    ///
    /// <para><b>sessionId 为空时取当前运行作用域</b>，仍然取不到就返回空列表 ——
    /// 绝不退化成"扫全部会话"，那是批量误操作的入口。</para>
    /// </summary>
    public static IReadOnlyList<SessionFileSummary> ListSession(string? sessionId = null)
    {
        var result = new List<SessionFileSummary>();

        try
        {
            var sid = string.IsNullOrWhiteSpace(sessionId)
                ? Core.Models.AgentSessionScope.Effective
                : sessionId;

            if (string.IsNullOrWhiteSpace(sid)) return result;

            foreach (var (path, versions) in LoadIndex())
            {
                SessionFileSummary? summary = null;

                foreach (var snapshot in versions)
                {
                    if (!string.Equals(snapshot.SessionId, sid, StringComparison.Ordinal)) continue;

                    if (summary is null)
                    {
                        summary = new SessionFileSummary
                        {
                            Path = path,
                            FirstSnapshotId = snapshot.Id,
                            FirstAt = snapshot.At,
                            Created = !snapshot.Existed,
                        };
                    }
                    else if (string.CompareOrdinal(snapshot.Id, summary.FirstSnapshotId) < 0)
                    {
                        // 目录名以时间戳开头 ⇒ 字符串序即时间序
                        summary.FirstSnapshotId = snapshot.Id;
                        summary.FirstAt = snapshot.At;
                        summary.Created = !snapshot.Existed;
                    }

                    summary.Versions++;
                }

                if (summary is not null) result.Add(summary);
            }

            result.Sort((x, y) => string.Compare(x.Path, y.Path, StringComparison.OrdinalIgnoreCase));
        }
        catch { /* 列不出来就返回已收集的 */ }

        return result;
    }

    /// <summary>批量回退里"被别的会话改过、因此没动"的那一个文件。</summary>
    public sealed record SessionConflict(string Path, Conflict Conflict);

    /// <summary>批量回退的结果。★ 冲突与错误分开：冲突是"需要人决定"，错误是"做不了"。</summary>
    public sealed record SessionRestoreResult(
        int Restored,
        IReadOnlyList<SessionConflict> Conflicts,
        IReadOnlyList<string> Errors);

    /// <summary>
    /// 把某次会话改过的**所有**文件一次性退回到会话动手之前。
    ///
    /// <para>★ 每个文件都走 <see cref="Restore"/>，所以每次回退都会先留底 —— 整批也能再撤销。</para>
    ///
    /// <para>★★ 2026-12-09（G9 冲突预检）：默认**跳过**那些"在你选中的版本之后被别的会话改过"的文件，
    /// 把它们原样放进 <see cref="SessionRestoreResult.Conflicts"/> 交回调用方。
    /// 旧实现直接覆盖，只在注释里承认风险 —— 批量操作里"悄悄覆盖另一个会话的成果"是不能接受的：
    /// 用户点的是"退回我这个会话"，不是"把别人的改动也一起抹掉"。</para>
    ///
    /// <para><paramref name="force"/> = <c>true</c> 时按原样全退（仍然逐个留底）。</para>
    /// </summary>
    public static SessionRestoreResult RestoreSession(string? sessionId = null, bool force = false)
    {
        var errors = new List<string>();
        var conflicts = new List<SessionConflict>();
        var changes = ListSession(sessionId);

        if (changes.Count == 0)
            return new SessionRestoreResult(0, conflicts,
                new[] { "这个会话没有可回退的文件改动（或当前不在会话作用域内）。" });

        // ★ 一次扫盘，N 个文件共用（否则每个文件各扫一遍全部快照）
        var index = LoadIndex();
        var restored = 0;

        foreach (var change in changes)
        {
            if (RestoreCore(change.Path, change.FirstSnapshotId, force, index, out var message, out var conflict))
            {
                restored++;
                continue;
            }

            if (conflict is not null) conflicts.Add(new SessionConflict(change.Path, conflict));
            else errors.Add($"{change.Path}: {message}");
        }

        return new SessionRestoreResult(restored, conflicts, errors);
    }

    /// <summary>
    /// 清理：每个文件只留最近 <paramref name="keepPerFile"/> 个版本。
    /// 返回删掉了几个目录。<b>绝不抛</b>（启动期会调）。
    /// </summary>
    public static int Prune(int keepPerFile = DefaultKeepPerFile)
    {
        var removed = 0;

        try
        {
            if (!Directory.Exists(Root)) return 0;

            var byFile = new Dictionary<string, List<(string Dir, string Id)>>(StringComparer.OrdinalIgnoreCase);

            foreach (var dir in Directory.GetDirectories(Root))
            {
                var meta = Path.Combine(dir, "meta.json");
                if (!File.Exists(meta))
                {
                    // 没有 meta 的残骸（上次写到一半被杀）—— 直接清掉
                    try { Directory.Delete(dir, recursive: true); removed++; } catch { }
                    continue;
                }

                Snapshot? snapshot;
                try { snapshot = JsonSerializer.Deserialize<Snapshot>(File.ReadAllText(meta), Json); }
                catch { continue; }

                if (snapshot is null) continue;

                if (!byFile.TryGetValue(snapshot.Path, out var list))
                    byFile[snapshot.Path] = list = new();

                list.Add((dir, Path.GetFileName(dir)));
            }

            foreach (var list in byFile.Values)
            {
                // 名字以时间戳开头 ⇒ 倒序后超出的就是最旧的
                foreach (var (dir, _) in list.OrderByDescending(x => x.Id, StringComparer.Ordinal)
                                             .Skip(Math.Max(1, keepPerFile)))
                {
                    try { Directory.Delete(dir, recursive: true); removed++; } catch { }
                }
            }
        }
        catch { /* 清理失败不影响主流程 */ }

        return removed;
    }
}
