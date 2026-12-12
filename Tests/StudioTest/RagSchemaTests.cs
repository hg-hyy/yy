// ─────────────────────────────────────────────────────────────────────────────
// RagSchemaTests —— 向量表结构自检（2026-11-15）
//
// 真实故障：老机器上 7 月建的 rag.db 里 `documentation` 只有四列
// （Id/SourceName/SourceLink/Text），实体后来加了 `Section`，检索 SQL 一带它就炸，
// 而外层被 VectorData 包成 "Call to vector store failed." —— 完全看不出是结构问题。
//
// 这里钉住三件事：
//   ① 缺列能被认出来（否则不会重建，故障照旧）；
//   ② 结构正常时**不许**误判（否则每次启动都删索引，RAG 永远建不完）；
//   ③ 文件不存在/读不出来时**不许**删（自检失败不能当"结构过期"处理）。
// ─────────────────────────────────────────────────────────────────────────────

using Agent.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace StudioTest;

public class RagSchemaTests
{
    private static string NewDb(params string[] columns)
    {
        var path = Path.Combine(Path.GetTempPath(), "ts-rag", Guid.NewGuid().ToString("N")[..8] + ".db");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        // ★ Pooling=False：默认池化时 Dispose 只是把连接放回池里，文件句柄不释放，
        //   后面 File.Delete 全部撞"被占用"（四个失败案例都是它）。
        using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"CREATE TABLE documentation ({string.Join(", ", columns.Select(c => c + " TEXT"))})";
        cmd.ExecuteNonQuery();

        return path;
    }

    [Fact]
    public void MissingColumns_DetectsTheRealFailure()
    {
        // 7 月的老表结构：没有 Section
        var db = NewDb("Id", "SourceName", "SourceLink", "Text");

        var missing = RagSchema.MissingColumns(db);

        missing.Should().ContainSingle().Which.Should().Be("Section",
            "认不出来就不会重建，'no such column' 会一直复现");

        File.Delete(db);
    }

    [Fact]
    public void MissingColumns_IsEmpty_WhenSchemaIsCurrent()
    {
        var db = NewDb("Id", "SourceName", "SourceLink", "Text", "Section");

        RagSchema.MissingColumns(db).Should().BeEmpty("结构正常时不能重建——否则每次启动都白删索引");

        File.Delete(db);
    }

    [Fact]
    public void MissingColumns_IsEmpty_WhenFileMissing()
    {
        RagSchema.MissingColumns(Path.Combine(Path.GetTempPath(), "不存在_" + Guid.NewGuid().ToString("N") + ".db"))
            .Should().BeEmpty();
    }

    [Fact]
    public void MissingColumns_IsEmpty_WhenTableMissing()
    {
        // 空库（还没有 documentation 表）：交给 EnsureCollectionExistsAsync 新建，不算过期
        var path = Path.Combine(Path.GetTempPath(), "ts-rag", Guid.NewGuid().ToString("N")[..8] + ".db");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (var conn = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE TABLE other (x TEXT)";
            cmd.ExecuteNonQuery();
        }

        RagSchema.MissingColumns(path).Should().BeEmpty();
        File.Delete(path);
    }

    [Fact]
    public void TryDropDatabase_DeletesFile()
    {
        var db = NewDb("Id", "Text");

        RagSchema.TryDropDatabase(db, out var error).Should().BeTrue();
        error.Should().BeNull();
        File.Exists(db).Should().BeFalse("旧库必须真的被删掉，重建才会发生");
    }

    [Fact]
    public void RequiredColumns_MatchTheEntityContract()
    {
        // 加字段时这条会提醒：RagSchema 与 DocumentationChunk 必须同步
        RagSchema.RequiredColumns.Should().Contain(["Id", "SourceName", "SourceLink", "Text", "Section"]);
    }
}
