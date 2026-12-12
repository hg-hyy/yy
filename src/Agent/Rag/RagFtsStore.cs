using System.Security.Cryptography;
using System.Text;
using Core.Helpers;
using Microsoft.Data.Sqlite;

namespace Agent.Rag;

/// <summary>
/// RAG 的 BM25 一路（2026-12-04，调研报告 ②）。
///
/// <para><b>为什么另建表而不是改向量表</b>：<c>SqliteVectorStore</c>（MEVD）自己管表结构，
/// 我们不该往它里面塞列。这里在**同一个 rag.db** 里另建两张表：FTS5 倒排 + 一张元数据表
/// （存 Source/Section/Text，检索时直接返回，不必再回查向量库）。</para>
///
/// <para><b>为什么需要它</b>：向量对**精确标识符**天然弱 —— 用例 ID、错误码 <c>CS0246</c>、
/// 文件路径、中文专有名词，这些是测试场景里最高频的查询形态，而它们恰恰是 BM25 的强项。
/// Hindsight 的做法是四路并行再 RRF 融合，我们这里先补上最值的一路。</para>
///
/// <para><b>兼容</b>：FTS 表还没建/是空的（旧索引没重建过）时，<see cref="Search"/> 返回空列表 ——
/// 调用方退化成"只用向量"，不报错、不影响检索。</para>
/// </summary>
public static class RagFtsStore
{
    private const string Schema = """
        CREATE TABLE IF NOT EXISTS RagFtsMeta (
            Id         INTEGER PRIMARY KEY AUTOINCREMENT,
            ChunkKey   TEXT NOT NULL UNIQUE,
            SourceName TEXT,
            Section    TEXT,
            Body       TEXT
        );
        CREATE VIRTUAL TABLE IF NOT EXISTS RagFts USING fts5(Body, tokenize='unicode61');
        CREATE INDEX IF NOT EXISTS idx_ragftsmeta_key ON RagFtsMeta(ChunkKey);
        """;

    /// <summary>建表。FTS5 不可用时抛 <see cref="SqliteException"/>，由调用方降级。</summary>
    public static void EnsureSchema(string dbPath)
    {
        using var conn = new SqliteConnection($"Data Source={dbPath}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = Schema;
        cmd.ExecuteNonQuery();
    }

    /// <summary>一段文本的稳定键：同一 Source/Section/Text 只索引一条。</summary>
    public static string KeyOf(string? source, string? section, string? text)
    {
        var raw = $"{source}\u0001{section}\u0001{text}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(hash, 0, 16);
    }

    /// <summary>写入一批（已存在的按 ChunkKey 覆盖）。</summary>
    public static int Upsert(string dbPath, IEnumerable<(string Source, string Text, string? Section)> rows)
    {
        using var conn = new SqliteConnection($"Data Source={dbPath}");
        conn.Open();
        using var tx = conn.BeginTransaction();

        int n = 0;
        foreach (var (source, text, section) in rows)
        {
            if (string.IsNullOrWhiteSpace(text)) continue;

            string key = KeyOf(source, section, text);

            // 先清旧行（FTS 没有 upsert），再插元数据 + FTS
            long oldId;
            using (var q = conn.CreateCommand())
            {
                q.Transaction = tx;
                q.CommandText = "SELECT Id FROM RagFtsMeta WHERE ChunkKey=$k";
                q.Parameters.AddWithValue("$k", key);
                var got = q.ExecuteScalar();
                if (got is null or DBNull) { oldId = 0; }
                else
                {
                    oldId = Convert.ToInt64(got);
                    using var d = conn.CreateCommand();
                    d.Transaction = tx;
                    d.CommandText = "DELETE FROM RagFts WHERE rowid=$id; DELETE FROM RagFtsMeta WHERE Id=$id;";
                    d.Parameters.AddWithValue("$id", oldId);
                    d.ExecuteNonQuery();
                }
            }

            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT INTO RagFtsMeta (ChunkKey, SourceName, Section, Body) VALUES ($k, $s, $sec, $b);
                SELECT last_insert_rowid();
                """;
            ins.Parameters.AddWithValue("$k", key);
            ins.Parameters.AddWithValue("$s", source ?? "");
            ins.Parameters.AddWithValue("$sec", section ?? "");
            ins.Parameters.AddWithValue("$b", text);
            long id = Convert.ToInt64(ins.ExecuteScalar());

            using var insFts = conn.CreateCommand();
            insFts.Transaction = tx;
            insFts.CommandText = "INSERT INTO RagFts(rowid, Body) VALUES ($id, $b)";
            insFts.Parameters.AddWithValue("$id", id);
            insFts.Parameters.AddWithValue("$b", SqliteFts.IndexText(text));   // ← 中文逐字预切
            insFts.ExecuteNonQuery();

            n++;
        }

        tx.Commit();
        return n;
    }

    /// <summary>按 ChunkKey 删除（索引重建时清掉已消失的段落）。</summary>
    public static int Delete(string dbPath, IEnumerable<string> keys)
    {
        using var conn = new SqliteConnection($"Data Source={dbPath}");
        conn.Open();
        using var tx = conn.BeginTransaction();

        int n = 0;
        foreach (var k in keys)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                DELETE FROM RagFts WHERE rowid IN (SELECT Id FROM RagFtsMeta WHERE ChunkKey=$k);
                DELETE FROM RagFtsMeta WHERE ChunkKey=$k;
                """;
            cmd.Parameters.AddWithValue("$k", k);
            n += cmd.ExecuteNonQuery();
        }

        tx.Commit();
        return n;
    }

    /// <summary>按来源清空（某个文件重索引前先清掉它上一版的所有段落，保证幂等）。</summary>
    public static int DeleteBySource(string dbPath, string sourceName)
    {
        using var conn = new SqliteConnection($"Data Source={dbPath}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            DELETE FROM RagFts WHERE rowid IN (SELECT Id FROM RagFtsMeta WHERE SourceName=$s);
            DELETE FROM RagFtsMeta WHERE SourceName=$s;
            """;
        cmd.Parameters.AddWithValue("$s", sourceName ?? "");
        return cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// BM25 检索。表不存在/为空时返回空列表（调用方退化成只用向量）。
    /// <para>分数是 SQLite 的 <c>bm25()</c>：**越小越相关**（负数）。</para>
    /// </summary>
    public static List<(string Source, string Text, string? Section, double Score)> Search(
        string dbPath, string query, int limit)
    {
        var hits = new List<(string, string, string?, double)>();
        if (string.IsNullOrWhiteSpace(query)) return hits;
        if (!File.Exists(dbPath)) return hits;

        string match = SqliteFts.Query(query);
        if (match.Length == 0) return hits;

        try
        {
            using var conn = new SqliteConnection($"Data Source={dbPath};Default Timeout=5");
            conn.Open();

            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT m.SourceName, m.Body, m.Section, bm25(RagFts) AS score
                FROM RagFts
                JOIN RagFtsMeta m ON m.Id = RagFts.rowid
                WHERE RagFts MATCH $q
                ORDER BY score
                LIMIT $n
                """;
            cmd.Parameters.AddWithValue("$q", match);
            cmd.Parameters.AddWithValue("$n", Math.Clamp(limit, 1, 200));

            using var rd = cmd.ExecuteReader();
            while (rd.Read())
            {
                hits.Add((
                    rd.IsDBNull(0) ? "" : rd.GetString(0),
                    rd.IsDBNull(1) ? "" : rd.GetString(1),
                    rd.IsDBNull(2) ? null : rd.GetString(2),
                    rd.IsDBNull(3) ? 0 : rd.GetDouble(3)));
            }
        }
        catch (SqliteException)
        {
            // FTS5 不可用 / 表还没建 —— 静默退化成"只用向量"
        }

        return hits;
    }

    /// <summary>已索引段落数（诊断用）。</summary>
    public static long Count(string dbPath)
    {
        if (!File.Exists(dbPath)) return 0;
        try
        {
            using var conn = new SqliteConnection($"Data Source={dbPath};Default Timeout=5");
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM RagFtsMeta";
            return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
        }
        catch (SqliteException) { return 0; }
    }
}
