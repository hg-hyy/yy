// ─────────────────────────────────────────────────────────────────────────────
// RagSchema —— 向量表结构自检（2026-11-15）
//
// 病灶：`VectorStoreCollection.EnsureCollectionExistsAsync` **只建不改**。
// 实体加了 `Section` 之后，老机器上 7 月建的 `rag.db` 里仍是四列：
//   Id / SourceName / SourceLink / Text
// 于是每次检索生成的 SQL 一带 `Section` 就撞：
//   SqliteException: SQLite Error 1: 'no such column: documentation.Section'
// 而外层被 VectorData 包成 "Call to vector store failed."，一眼看不出是结构问题。
//
// 做法：**建库之前先比对列**。缺列就把旧库删掉——索引是可再生的（文档还在磁盘上），
// 写字段迁移不值得：列一多、类型一变，迁移脚本本身就会成为下一个 bug 源。
// 删库之后 `InitializeRagAsync` 里既有的「库不存在则作废索引清单」分支会自动触发全量重建。
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;

namespace Agent.Services;

internal static class RagSchema
{
    /// <summary>
    /// 当前版本 <c>DocumentationChunk</c> 要求的数据列。
    /// ★ 与 `Agent/Rag/RagIndexer.cs` 的属性保持一致；加字段时**必须同步这里**，
    ///   否则老库不会被识别为过期，又会回到 "no such column"。
    /// 向量列不在此列（SqliteVec 存在 `vec_documentation` 虚表里）。
    /// </summary>
    public static readonly string[] RequiredColumns =
    [
        "Id", "SourceName", "SourceLink", "Text", "Section",
    ];

    /// <summary>
    /// 返回库里**缺失**的列。三种情况都返回空数组（=不要重建）：
    /// 文件不存在（会被新建）、表不存在（首次建库）、读不出来（不该因为自检失败就删用户数据）。
    /// </summary>
    public static IReadOnlyList<string> MissingColumns(string dbPath, string table = "documentation")
    {
        if (string.IsNullOrWhiteSpace(dbPath) || !File.Exists(dbPath))
            return Array.Empty<string>();

        try
        {
            // ★ Pooling=False：Microsoft.Data.Sqlite 默认把连接放回池里（句柄不释放），
            //   读完不放手的话，后面 TryDropDatabase 的 File.Delete 会撞"文件被占用"。
            using var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly;Pooling=False");
            conn.Open();

            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"PRAGMA table_info('{table}')";

            var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) cols.Add(reader.GetString(1));

            // 表还不存在 ⇒ 由 EnsureCollectionExistsAsync 新建，不算过期
            if (cols.Count == 0) return Array.Empty<string>();

            return RequiredColumns.Where(c => !cols.Contains(c)).ToList();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>把旧库删掉（失败返回 false，调用方只记日志）。</summary>
    /// <remarks>
    /// ★ 删之前必须 <see cref="SqliteConnection.ClearAllPools"/>：Microsoft.Data.Sqlite 默认池化，
    ///   产品侧 VectorStore 的连接哪怕已 Dispose 也被池握着句柄 —— 不清池，rag.db 永远"被占用"，
    ///   我们就只能对着用户报"请手动删除"，而这正是这条自检想替用户省掉的一步。
    /// </remarks>
    public static bool TryDropDatabase(string dbPath, out string? error)
    {
        error = null;
        try
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath)) File.Delete(dbPath);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }
}
