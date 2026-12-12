// ─────────────────────────────────────────────────────────────────────────────
// ChatHistorySchema —— 历史表结构自检 + 就地升级（2026-11-15）
//
// 病灶：`VectorStoreCollection.EnsureCollectionExistsAsync` **只建不改**（与 RagSchema 同一个坑）。
// C5 给 `ChatHistoryItem` 加了 `Seq` 之后，老机器上已有的 `ChatHistory` 表仍只有
//   Key / SessionId / Timestamp / SerializedMessage / MessageText
// 于是每次读历史生成的 SQL 一带 `"Seq"` 就撞：
//   SqliteException: SQLite Error 1: 'no such column: "Seq" - should this be a string literal in single-quotes?'
// 外层又被 VectorData 包成 "Call to vector store failed." ⇒ 用户侧看到的是
// 「**每条消息都崩**」，栈里只有 Provider，完全看不出是表结构问题。
//
// ★★★ 为什么这里**不能**照抄 RagSchema 的「删库重建」：
//   `rag.db` 是可再生的索引（文档还在磁盘上），`chat_history.db` 是**用户的聊天记录**。
//   删了等于把用户所有会话清空 —— 宁可迁移，绝不删除。
//
// 做法：建库之前先比对列，缺什么就 `ALTER TABLE ... ADD COLUMN` 补什么。
//   · `Seq` 补成 `INTEGER NOT NULL DEFAULT 0` ⇒ 老数据 Seq=0，
//     `(Timestamp, Seq)` 排序自动退化为「只按时间」，正是 C5 对老会话承诺的行为；
//   · 其余列补成 `TEXT`（可为 NULL），不改变既有行的语义。
//
// ★ 表还不存在（首次建库）⇒ 什么都不做，交给 `EnsureCollectionExistsAsync` 按当前实体建全。
// ★ 读不出来（库被锁 / 文件坏了）⇒ **不抛、不改**，只返回空并把原因交给调用方记日志：
//   自检失败绝不能变成「把用户历史弄坏」的第二步。
// ─────────────────────────────────────────────────────────────────────────────

using Core.Services;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Agent.Services;

internal static class ChatHistorySchema
{
    /// <summary>历史集合的表名（与 <c>VectorChatHistoryProvider</c> 的 <c>GetCollection(..., "ChatHistory")</c> 同源）。</summary>
    public const string TableName = "ChatHistory";

    /// <summary>
    /// 当前版本 <c>ChatHistoryItem</c> 要求的数据列。
    /// ★ 与 `Agent/Providers/VectorChatHistoryProvider.cs` 里 `ChatHistoryItem` 的属性保持一致；
    ///   **加字段时必须同步这里**，否则老库不会被识别为缺列，又会回到 "no such column"。
    ///   向量列不在此列（SqliteVec 存在 `vec_*` 虚表里）。
    /// </summary>
    public static readonly string[] RequiredColumns =
    [
        "Key", "SessionId", "Timestamp", "Seq", "SerializedMessage", "MessageText",
    ];

    /// <summary>
    /// 只影响**我们自己 ALTER 出来的那一列**的声明类型（已有列的类型不动）。
    /// SQLite 是动态类型，声明错也不至于存不进去，但声明对了才能让
    /// `NOT NULL DEFAULT 0` 对老行生效 —— `Seq` 必须走这一档。
    /// </summary>
    private static readonly Dictionary<string, string> ColumnTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Key"] = "TEXT",
        ["SessionId"] = "TEXT",
        ["Timestamp"] = "TEXT",
        ["Seq"] = "INTEGER",
        ["SerializedMessage"] = "TEXT",
        ["MessageText"] = "TEXT",
    };

    private static readonly Regex SafeTableName = new("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled);

    /// <summary>
    /// 返回库里**缺失**的列。三种情况都返回空数组（= 不需要迁移）：
    /// 文件不存在（会被新建）、表不存在（首次建库）、读不出来（不能因为自检失败就动用户数据）。
    /// </summary>
    public static IReadOnlyList<string> MissingColumns(string dbPath, string table = TableName)
    {
        if (!IsUsablePath(dbPath, table, out _, out var exists) || !exists) return Array.Empty<string>();

        try
        {
            using var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly;Pooling=False");
            conn.Open();
            var cols = ReadColumns(conn, table);
            if (cols.Count == 0) return Array.Empty<string>();   // 表不存在 ⇒ 首次建库
            return RequiredColumns.Where(c => !cols.Contains(c)).ToList();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>
    /// 把缺失的列补上（就地 ALTER，不动数据）。返回**本次实际新增**的列名。
    ///
    /// <para>幂等：没有缺列就直接返回空列表，不做任何写入。</para>
    /// <para>失败时返回空并把原因写进 <paramref name="error"/>，**绝不抛**
    /// —— 迁移失败不该让 Agent 装配不上；真失败时读历史仍会报错，但至少启动日志里有原因。</para>
    /// </summary>
    public static IReadOnlyList<string> EnsureColumns(
        string dbPath, out string? error, string table = TableName)
    {
        error = null;
        if (!IsUsablePath(dbPath, table, out var why, out var exists)) { error = why; return Array.Empty<string>(); }
        if (!exists) return Array.Empty<string>();   // 还没有库 ⇒ 交给 EnsureCollectionExistsAsync

        try
        {
            using var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False");
            conn.Open();

            var cols = ReadColumns(conn, table);
            if (cols.Count == 0) return Array.Empty<string>();   // 表不存在

            var added = new List<string>();
            foreach (var column in RequiredColumns)
            {
                if (cols.Contains(column)) continue;

                var type = ColumnTypes.TryGetValue(column, out var t) ? t : "TEXT";
                // 数值列给 NOT NULL DEFAULT 0：老行拿到 0，排序/反序列化都不会遇到 NULL。
                var tail = type == "INTEGER" ? " NOT NULL DEFAULT 0" : "";
                using var cmd = conn.CreateCommand();
                cmd.CommandText = $"ALTER TABLE \"{table}\" ADD COLUMN \"{column}\" {type}{tail}";
                cmd.ExecuteNonQuery();
                added.Add(column);
            }

            return added;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return Array.Empty<string>();
        }
    }

    /// <summary>
    /// 把历史库切到 WAL，并放宽忙等（2026-11-22，多人共用场景）。
    ///
    /// <para><b>为什么必须改</b>：默认 <c>journal_mode=DELETE</c>，写事务会拿排他锁；
    /// 多个人同时写历史时，后到的写直接 <c>SQLITE_BUSY</c> —— 用户看到的是
    /// 「回答到一半报数据库错误」，而日志里只有一句 database is locked。</para>
    ///
    /// <para><b>WAL 是库级持久属性</b>：设一次写进库头，之后**所有**连接
    /// （包括 <c>SqliteVectorStore</c> 自己开的那些）都生效，不用改它的连接串。
    /// <c>journal_mode</c> 不能放在事务里，所以用独立连接、独立执行。</para>
    ///
    /// <para>库文件不存在就跳过（首次建库后由下一次启动补上）；失败只记日志，绝不让装配失败。</para>
    /// </summary>
    public static void EnableWal(string dbPath, Core.Interfaces.ILogService? logService)
    {
        try
        {
            if (!File.Exists(dbPath)) return;

            using var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False");
            conn.Open();

            using var modeCmd = conn.CreateCommand();
            modeCmd.CommandText = "PRAGMA journal_mode=WAL;";
            var mode = modeCmd.ExecuteScalar()?.ToString();

            using var busyCmd = conn.CreateCommand();
            // busy_timeout 是**连接级**的，对 SqliteVectorStore 自己开的连接不生效 ——
            // 这行只保证本连接不被瞬时写锁打断；真正兜住并发的是 WAL（库级持久）
            // + 连接串里的 Default Timeout（见 AgentFactory）。
            busyCmd.CommandText = "PRAGMA busy_timeout=5000;";
            busyCmd.ExecuteNonQuery();

            if (!string.Equals(mode, "wal", StringComparison.OrdinalIgnoreCase))
                logService?.AddLog("ChatHistory",
                    $"历史库没能切到 WAL（当前 {mode}）：多人同时写入时可能出现 database is locked", "warning");
        }
        catch (Exception ex)
        {
            logService?.AddLog("ChatHistory", $"设置 WAL 失败：{ex.Message}", "warning");
        }
    }

    /// <summary>
    /// 建库前的标准入口：迁移 + 记日志。放在 `new SqliteVectorStore(...)` **之前**调用，
    /// 保证第一次读历史时列已经齐了。
    /// </summary>
    /// <returns>本次新增的列（空 = 无需迁移）。</returns>
    public static IReadOnlyList<string> Migrate(string dbPath, Core.Interfaces.ILogService? logService)
    {
        // 先切 WAL：多个人同时写历史时，否则后到的写直接撞 SQLITE_BUSY
        EnableWal(dbPath, logService);

        var added = EnsureColumns(dbPath, out var error);
        if (!string.IsNullOrEmpty(error))
        {
            // 这里只 warn：装配继续，用户至少在启动日志里能看到"为什么历史读不出来"。
            logService?.AddLog("AgentHistory",
                $"历史表结构自检失败（{dbPath}）：{error}。若之后报 'no such column: \"Seq\"'，"
                + "说明表没升级成功，请关闭程序后重试，或备份并删除 chat_history.db。", "warning");
        }
        else if (added.Count > 0)
        {
            // 成功分支一定要留痕：老用户"历史突然能读了"必须能对上这条日志，否则下次没人知道发生过迁移。
            logService?.AddLog("AgentHistory",
                $"历史表结构已就地升级：补列 {string.Join(", ", added)}（老数据保留，Seq=0 表示只按时间排序）", "notice");
        }
        return added;
    }

    // ── 内部 ────────────────────────────────────────────────────────────────

    /// <summary>路径与表名合法性检查。<paramref name="exists"/> 为 false 表示"还没建库"（不是错误）。</summary>
    private static bool IsUsablePath(string dbPath, string table, out string? why, out bool exists)
    {
        why = null;
        exists = false;

        if (string.IsNullOrWhiteSpace(dbPath)) { why = "dbPath 为空"; return false; }
        if (!SafeTableName.IsMatch(table))     { why = $"表名不合法：{table}"; return false; }
        if (!File.Exists(dbPath)) return true;   // 还没建库，调用方按"无需迁移"处理

        exists = true;
        return true;
    }

    /// <summary>读表的所有列名（大小写不敏感）。表不存在时返回空集合。</summary>
    private static HashSet<string> ReadColumns(SqliteConnection conn, string table)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info(\"{table}\")";

        var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) cols.Add(reader.GetString(1));   // 0=cid 1=name 2=type ...
        return cols;
    }
}
