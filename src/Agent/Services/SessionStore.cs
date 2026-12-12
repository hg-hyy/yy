using Core.Services;
using Core.Interfaces;
using Core.Models;
using Newtonsoft.Json;
using System.IO;


namespace Agent.Services;

public class SessionStore
{
    /// <summary>会话数据根：与配置/工作区同一个数据根（2026-11-22，<c>--data-root</c> 生效）。</summary>
    public static string AppDataRoot => Core.Services.DataRoot.Resolve();

    private string SessionsFolder => Path.Combine(AppDataRoot, "Sessions");

    private string IndexPath => Path.Combine(SessionsFolder, "sessions_index.json");

    private readonly object _lock = new();

    private ILogService _logService;
    public SessionStore(ILogService logService)
    {
        _logService = logService;
        if (!Directory.Exists(SessionsFolder))
            Directory.CreateDirectory(SessionsFolder);
    }

    // ★★★ 2026-12-04（P0-4）：删掉 `history_{sid}.json` 那一套
    //   （Save / LoadBySessionId / GetRecentSession / Clear）。
    //
    //   它曾是"按会话存最近 50 条聊天"的实现，但消息真源早已迁到 chat_history.db
    //   （VectorChatHistoryProvider），这四个方法全仓 **0 调用方** —— 只剩下磁盘上无人读的旧文件，
    //   以及一份 `TakeLast(50)` 的硬截断，与 db / jsonl 两轨的裁剪策略互不知情。
    //   三轨真源的坏处不是"多占一点盘"，而是"历史里有什么"取决于读哪一轨。
    //
    //   不要再加回来：会话消息的唯一真源是 chat_history.db，
    //   事件审计走 logs/sessions/*.jsonl（不承诺重放，只承诺"发生过什么"）。

    #region vector

    // 读取会话元数据（不含消息内容，消息和AI记忆都在 chat_history.db 里）
    public List<SessionHeader> GetAllSessions()
    {
        lock (_lock)
        {
            var list = TryLoadIndexLocked();
            // 读失败时返回空集合（老行为，调用方不需要处理 null）——但失败原因已经落日志，
            // 且 TryLoadIndexLocked 会尝试备份恢复，不会让"索引看起来正常消失"。
            return (list ?? new List<SessionHeader>()).OrderByDescending(s => s.LastUpdateTime).ToList();
        }
    }

    /// <summary>
    /// 读索引：解析失败先尝试 <c>.bak</c>，仍不行就保留一份 <c>.corrupt-时间戳</c> 副本并返回 null。
    ///
    /// <para>★★★ 2026-11-29(P2-24)：返回 null 与"空列表"**必须区分**。旧实现读失败直接返回空，
    /// 紧接着 <see cref="UpsertSession"/> 会拿这份空表去覆盖索引 —— 一次半写/磁盘满就让
    /// 全部会话元数据"正常消失"，且没有任何备份可回。</para>
    /// </summary>
    private List<SessionHeader>? TryLoadIndexLocked()
    {
        if (!File.Exists(IndexPath)) return new List<SessionHeader>();

        try
        {
            var json = File.ReadAllText(IndexPath);
            return JsonConvert.DeserializeObject<List<SessionHeader>>(json) ?? new List<SessionHeader>();
        }
        catch (Exception ex)
        {
            _logService.AddLog("SessionStore", $"读取会话索引失败: {ex.Message}", "error");

            // ① 上一次的完好备份：恢复出来继续用（用户视角只是"没丢"，不需要知道细节）
            try
            {
                var backup = IndexPath + ".bak";
                if (File.Exists(backup))
                {
                    var restored = JsonConvert.DeserializeObject<List<SessionHeader>>(File.ReadAllText(backup));
                    if (restored is not null)
                    {
                        _logService.AddLog("SessionStore",
                            $"已从备份恢复会话索引（{restored.Count} 条；原文件损坏，已保留）", "warn");
                        return restored;
                    }
                }
            }
            catch { /* 备份也坏了：继续走保留副本 */ }

            // ② 留一份坏文件副本：否则下一次保存会把它直接覆盖，唯一的线索就没了
            try
            {
                File.Copy(IndexPath, $"{IndexPath}.corrupt-{DateTime.Now:yyyyMMddHHmmss}", overwrite: true);
            }
            catch { /* 考不考得下来都不影响主流程 */ }

            return null;
        }
    }

    // 新增或更新一条会话元数据（含 SessionDbKey）
    public void UpsertSession(SessionHeader header)
    {
        lock (_lock)
        {
            var all = TryLoadIndexLocked();
            if (all is null) { RefuseWrite(); return; }

            var existing = all.FirstOrDefault(s => s.SessionId == header.SessionId);
            if (existing != null)
            {
                existing.DisplayName = header.DisplayName;
                existing.SessionDbKey = header.SessionDbKey ?? existing.SessionDbKey;
                existing.LastUpdateTime = header.LastUpdateTime;
                existing.SessionStateJson = header.SessionStateJson;
            }
            else
            {
                all.Add(header);
            }
            SaveIndex(all);
        }
    }

    public void DeleteSession(string sessionId)
    {
        lock (_lock)
        {
            var all = TryLoadIndexLocked();
            if (all is null) { RefuseWrite(); return; }
            all.RemoveAll(s => s.SessionId == sessionId);
            SaveIndex(all);
        }
    }

    public void DeleteSessions(IEnumerable<string> sessionIds)
    {
        lock (_lock)
        {
            var all = TryLoadIndexLocked();
            if (all is null) { RefuseWrite(); return; }
            var idSet = sessionIds.ToHashSet();
            all.RemoveAll(s => idSet.Contains(s.SessionId));
            SaveIndex(all);
        }
    }

    public void ClearAll()
    {
        lock (_lock)
        {
            // 清空是显式意图：索引读不出来也照清（这里不存在"用空表覆盖"的风险，因为本来就要空）
            SaveIndex(new List<SessionHeader>());
        }
    }

    /// <summary>索引损坏且备份不可用时**拒绝写入**：宁可这次没生效，也不能把仅存的数据覆盖掉。</summary>
    private void RefuseWrite()
        => _logService.AddLog("SessionStore",
            "会话索引损坏且备份不可用：本次修改未落盘（避免把仅存的数据覆盖成一条）。"
            + "原文件与 .corrupt-* 副本已保留，可手工修复后重试。", "error");

    /// <summary>
    /// 原子写索引 + 保留上一份完好备份。
    /// <para>★★★ 2026-11-29(P2-24)：旧实现 <c>File.WriteAllText</c> 直接覆盖 —— 写到一半
    /// 崩溃/磁盘满就留下半截 JSON，下次读失败（旧代码再把它当空表覆盖）⇒ 全量丢失。
    /// 现在：先原子替换，替换前把当前文件复制成 <c>.bak</c>，读失败时能自动恢复。</para>
    /// </summary>
    private void SaveIndex(List<SessionHeader> sessions)
    {
        var json = JsonConvert.SerializeObject(sessions, Formatting.Indented);

        try
        {
            if (File.Exists(IndexPath)) File.Copy(IndexPath, IndexPath + ".bak", overwrite: true);
        }
        catch { /* 备份失败不拦住保存本身 */ }

        Core.Helpers.AtomicFile.WriteAllText(IndexPath, json);
    }


    #endregion
}