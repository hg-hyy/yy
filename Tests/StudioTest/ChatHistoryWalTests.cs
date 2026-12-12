using Agent.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace StudioTest;

/// <summary>
/// 历史库的并发设置（2026-11-22）。
///
/// <para>病灶：<c>chat_history.db</c> 用默认 <c>journal_mode=DELETE</c>，写事务拿排他锁，
/// 多人同时写时后到的写直接 <c>SQLITE_BUSY</c> —— 用户看到的是"回答到一半报数据库错误"。</para>
///
/// <para>这里钉住两件事：WAL 真的生效（库头持久属性，跟连接无关），
/// 以及"库文件不存在时不要凭空造一个空库"（那会把首次建库流程搞乱）。</para>
/// </summary>
public class ChatHistoryWalTests
{
    private static string TempDb(out string dir)
    {
        dir = Path.Combine(Path.GetTempPath(), "ts-wal-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "chat_history.db");
    }

    [Fact]
    public void 历史库会被切到WAL()
    {
        var db = TempDb(out var dir);
        try
        {
            // 先造一个默认 journal_mode=DELETE 的库
            using (var conn = new SqliteConnection($"Data Source={db}"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "CREATE TABLE t(id INTEGER);";
                cmd.ExecuteNonQuery();
            }

            ChatHistorySchema.EnableWal(db, null);

            string? mode;
            using (var conn = new SqliteConnection($"Data Source={db};Pooling=False"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "PRAGMA journal_mode;";
                mode = cmd.ExecuteScalar()?.ToString();
            }

            mode.Should().Be("wal", "WAL 是库级持久设置，换连接也必须是 wal");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void 库文件不存在时不创建空库()
    {
        var db = TempDb(out var dir);
        try
        {
            ChatHistorySchema.EnableWal(db, null);

            // 不能因为"设 PRAGMA"就造出空库：首次建库要交给 EnsureCollectionExistsAsync
            File.Exists(db).Should().BeFalse();
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}
