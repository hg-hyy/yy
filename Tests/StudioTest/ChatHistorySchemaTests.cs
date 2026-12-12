// ─────────────────────────────────────────────────────────────────────────────
// ChatHistorySchemaTests —— 历史表结构就地升级（2026-11-15）
//
// 真实故障（真机栈已抓到）：C5 给 ChatHistoryItem 加了 `Seq`，但
// `EnsureCollectionExistsAsync` **只建不改** ⇒ 老库表里没这一列，每次读历史都撞
//   SqliteException: no such column: "Seq"
// 外层被 VectorData 包成 "Call to vector store failed."，用户侧表现是**每条消息都崩**。
//
// 这里钉住四件事（都是"不做就会重演"的）：
//   ① 缺列能认出来（认不出就不会迁移，故障照旧）；
//   ② 迁移用 ALTER 而**不是删库**——chat_history.db 是用户的聊天记录，删了等于清空所有会话；
//   ③ 老数据必须原样保留，且补出来的 Seq = 0（排序退化为只按时间，不影响老会话）；
//   ④ 幂等：没有缺列时一个字都不写（否则每次装配都白改一次库）。
// ─────────────────────────────────────────────────────────────────────────────

using Agent.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace StudioTest;

public class ChatHistorySchemaTests
{
    /// <summary>造一个"C5 之前"的老库：五列，没有 Seq，带两条真实数据。</summary>
    private static string NewLegacyDb(out string dir)
    {
        dir = Path.Combine(Path.GetTempPath(), "ts-chat-schema", Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "chat_history.db");

        // ★ Pooling=False：默认池化时 Dispose 只把连接放回池里、句柄不释放，
        //   后面 File.Delete 会撞"被占用"（RagSchemaTests 踩过同一个坑）。
        using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
        conn.Open();

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                CREATE TABLE "ChatHistory" (
                    "Key" TEXT NOT NULL PRIMARY KEY,
                    "SessionId" TEXT,
                    "Timestamp" TEXT,
                    "SerializedMessage" TEXT,
                    "MessageText" TEXT
                )
                """;
            cmd.ExecuteNonQuery();
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                INSERT INTO "ChatHistory" ("Key","SessionId","Timestamp","SerializedMessage","MessageText")
                VALUES ('k1','sess-a','2026-11-01T10:00:00+08:00','{"role":"user"}','旧消息一'),
                       ('k2','sess-a','2026-11-01T10:00:00+08:00','{"role":"assistant"}','旧消息二')
                """;
            cmd.ExecuteNonQuery();
        }

        return path;
    }

    private static List<string> Columns(string dbPath)
    {
        using var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """PRAGMA table_info("ChatHistory")""";
        var cols = new List<string>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) cols.Add(reader.GetString(1));
        return cols;
    }

    private static void Cleanup(string dir)
    {
        try { SqliteConnection.ClearAllPools(); Directory.Delete(dir, true); } catch { /* 临时目录 */ }
    }

    [Fact]
    public void MissingColumns_DetectsSeq_OnLegacyTable()
    {
        var db = NewLegacyDb(out var dir);
        try
        {
            ChatHistorySchema.MissingColumns(db).Should().ContainSingle().Which.Should().Be("Seq",
                "认不出来就不会迁移，'no such column' 会一直复现");
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public void EnsureColumns_AddsSeq_AndKeepsOldRows()
    {
        var db = NewLegacyDb(out var dir);
        try
        {
            var added = ChatHistorySchema.EnsureColumns(db, out var error);

            error.Should().BeNull();
            added.Should().ContainSingle().Which.Should().Be("Seq");
            Columns(db).Should().Contain("Seq");

            // ★ 老数据必须原样在，且补出来的 Seq = 0（不能用 NULL，否则 OrderBy 语义含糊）
            using var conn = new SqliteConnection($"Data Source={db};Pooling=False");
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """SELECT COUNT(*), MIN("Seq"), MAX("Seq") FROM "ChatHistory" """;
            using var reader = cmd.ExecuteReader();
            reader.Read();
            reader.GetInt64(0).Should().Be(2, "迁移只加列，绝不能动行");
            reader.GetInt64(1).Should().Be(0);
            reader.GetInt64(2).Should().Be(0);
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public void EnsureColumns_IsIdempotent()
    {
        var db = NewLegacyDb(out var dir);
        try
        {
            ChatHistorySchema.EnsureColumns(db, out _).Should().ContainSingle();

            // 第二次：没有缺列 ⇒ 一个字都不写（每次装配都改库是不可接受的）
            ChatHistorySchema.EnsureColumns(db, out var error).Should().BeEmpty();
            error.Should().BeNull();
            ChatHistorySchema.MissingColumns(db).Should().BeEmpty();
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public void EnsureColumns_DoesNotDropTheDatabase()
    {
        // ★★ 这条是本文件的核心：rag.db 可以删库重建，chat_history.db **绝对不行**。
        var db = NewLegacyDb(out var dir);
        try
        {
            var before = new FileInfo(db).Length;

            ChatHistorySchema.EnsureColumns(db, out _);

            File.Exists(db).Should().BeTrue("迁移永远不能把库删掉——那是用户的聊天记录");
            new FileInfo(db).Length.Should().BeGreaterThanOrEqualTo(before, "只加列，文件只会变大");
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public void EnsureColumns_IsNoOp_WhenTableMissing()
    {
        // 空库（还没有 ChatHistory 表）：交给 EnsureCollectionExistsAsync 按当前实体建全
        var dir = Path.Combine(Path.GetTempPath(), "ts-chat-schema", Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "chat_history.db");
        try
        {
            using (var conn = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "CREATE TABLE other (x TEXT)";
                cmd.ExecuteNonQuery();
            }

            ChatHistorySchema.EnsureColumns(path, out var error).Should().BeEmpty();
            error.Should().BeNull("表不存在不是错误，是首次建库");
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public void EnsureColumns_IsNoOp_WhenFileMissing()
    {
        // 连库都还没有：返回空，不建文件（建库是 SqliteVectorStore 的事）
        var path = Path.Combine(Path.GetTempPath(), "ts-chat-schema", Guid.NewGuid().ToString("N") + ".db");

        ChatHistorySchema.EnsureColumns(path, out var error).Should().BeEmpty();
        error.Should().BeNull();
        File.Exists(path).Should().BeFalse("自检不能替人建库，否则会造出一个没有表结构的空库");
    }

    [Fact]
    public void RequiredColumns_MatchTheEntityContract()
    {
        // 加字段时这条会提醒：ChatHistorySchema 与 ChatHistoryItem 必须同步
        ChatHistorySchema.RequiredColumns.Should().Contain(
            ["Key", "SessionId", "Timestamp", "Seq", "SerializedMessage", "MessageText"]);

        // 实体真源也必须带着 Seq（防止有人把 C5 的字段删了却留着迁移）
        var entity = File.ReadAllText(Path.Combine(
            TestRepo.Root(), "src", "Agent", "Providers", "VectorChatHistoryProvider.cs"));
        entity.Should().Contain("public long Seq { get; set; }");
    }

    [Fact]
    public void AgentFactory_MigratesBeforeOpeningTheStore()
    {
        // ★ 顺序即正确性：迁移必须在 `new SqliteVectorStore(...)` 之前。
        //   反过来的话，第一次读历史时列还没补，照样崩一次才修好。
        var src = File.ReadAllText(Path.Combine(
            TestRepo.Root(), "src", "Agent", "Services", "AgentFactory.cs"));

        int migrate = src.IndexOf("ChatHistorySchema.Migrate(dbPath", StringComparison.Ordinal);
        // ★ 2026-12-02：只钉到 `Data Source={dbPath}`，不把连接串后面的参数一起钉死。
        //   原来钉的是 `new SqliteVectorStore($"Data Source={dbPath}"`（带右引号），
        //   代码加上 `;Default Timeout=30` 之后这条就变成 -1 —— 而"顺序"本身没坏。
        //   钉得太死 = 每次调连接串都假红一次，久了就没人看这条断言了。
        int open = src.IndexOf("new SqliteVectorStore($\"Data Source={dbPath}", StringComparison.Ordinal);

        migrate.Should().BeGreaterThan(0, "建库前必须先做表结构升级");
        open.Should().BeGreaterThan(0);
        migrate.Should().BeLessThan(open, "顺序反了就等于没修：第一次读历史仍然会撞 no such column");
    }
}
