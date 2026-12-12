// ─────────────────────────────────────────────────────────────────────────────
// ChatHistorySchemaSqliteVecTests —— 用**真** SqliteVec 复现并验证那次真机崩溃（2026-11-15）
//
// 为什么要单独一份、而且要真跑一遍 toolkit：
//   `ChatHistorySchemaTests` 里的老表是**手写 DDL** 造出来的，它证明的是"我们的 ALTER 逻辑对"，
//   但证明不了"toolkit 真的会在 GetAsync 时炸、ALTER 之后真的能读"。
//   而这条 bug 的全部价值就在这两点上 —— 判据必须来自 toolkit 自己生成的 SQL。
//
// 复现步骤（与本机崩溃时的栈完全一致）：
//   ① 用**旧实体**（无 Seq）建集合 → 这就是用户机器上的老表；
//   ② 换成**新实体**读同一张表 ⇒ 必须抛 VectorStoreException（no such column: "Seq"）；
//   ③ 调 ChatHistorySchema.EnsureColumns ⇒ 再读 ⇒ 必须成功，且老行 Seq=0。
//
// ★ 只依赖本地 sqlite + 打包进来的 vec 扩展，不联网、不开真机窗口。
// ─────────────────────────────────────────────────────────────────────────────

using Agent.Services;
using CommunityToolkit.VectorData.SqliteVec;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.VectorData;
using Xunit;

namespace StudioTest;

public class ChatHistorySchemaSqliteVecTests
{
    // ── 旧实体：C5 之前的样子（没有 Seq）──────────────────────────────────
    private sealed class LegacyHistoryItem
    {
        [VectorStoreKey] public string? Key { get; set; }
        [VectorStoreData] public string? SessionId { get; set; }
        [VectorStoreData] public DateTimeOffset? Timestamp { get; set; }
        [VectorStoreData] public string? SerializedMessage { get; set; }
        [VectorStoreData] public string? MessageText { get; set; }
    }

    // ── 新实体：C5 之后的样子（多一个 Seq）────────────────────────────────
    private sealed class CurrentHistoryItem
    {
        [VectorStoreKey] public string? Key { get; set; }
        [VectorStoreData] public string? SessionId { get; set; }
        [VectorStoreData] public DateTimeOffset? Timestamp { get; set; }
        [VectorStoreData] public long Seq { get; set; }
        [VectorStoreData] public string? SerializedMessage { get; set; }
        [VectorStoreData] public string? MessageText { get; set; }
    }

    private static string NewDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ts-chat-vec", Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Cleanup(string dir)
    {
        try { SqliteConnection.ClearAllPools(); Directory.Delete(dir, true); } catch { /* 临时目录 */ }
    }

    [Fact]
    public async Task LegacyTable_BreaksNewEntity_AndMigrationFixesIt()
    {
        var dir = NewDir();
        var dbPath = Path.Combine(dir, "chat_history.db");
        try
        {
            var store = new SqliteVectorStore($"Data Source={dbPath}");

            // ① 旧实体建集合 = 用户机器上的老表
            var legacy = store.GetCollection<string, LegacyHistoryItem>("ChatHistory");
            await legacy.EnsureCollectionExistsAsync();
            await legacy.UpsertAsync(new LegacyHistoryItem
            {
                Key = "k1",
                SessionId = "sess-a",
                Timestamp = DateTimeOffset.Now.AddMinutes(-5),
                SerializedMessage = "{\"role\":\"user\"}",
                MessageText = "老消息",
            });

            // ② 新实体读同一张表：必须炸（这就是真机那条栈）
            var current = store.GetCollection<string, CurrentHistoryItem>("ChatHistory");
            var readOld = async () =>
            {
                var list = new List<CurrentHistoryItem>();
                await foreach (var r in current.GetAsync(x => x.SessionId == "sess-a", 10))
                    list.Add(r);
                return list;
            };

            await readOld.Should().ThrowAsync<VectorStoreException>(
                "老表没有 Seq 列，而 GetAsync 的 SQL 一定会带它——真机就是这么崩的");

            // ③ 就地补列之后必须能读，且老行 Seq=0（排序退化为只按时间）
            ChatHistorySchema.MissingColumns(dbPath).Should().ContainSingle().Which.Should().Be("Seq");
            ChatHistorySchema.EnsureColumns(dbPath, out var error).Should().ContainSingle().Which.Should().Be("Seq");
            error.Should().BeNull();

            var rows = await readOld();
            rows.Should().ContainSingle("迁移只加列，行数不能变");
            rows[0].MessageText.Should().Be("老消息");
            rows[0].Seq.Should().Be(0, "老数据没有序号 ⇒ 0 ⇒ 与 Timestamp 一起排序时等价于只按时间");
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task MigrationIsIdempotent_OnRealToolkitTable()
    {
        var dir = NewDir();
        var dbPath = Path.Combine(dir, "chat_history.db");
        try
        {
            var store = new SqliteVectorStore($"Data Source={dbPath}");
            var legacy = store.GetCollection<string, LegacyHistoryItem>("ChatHistory");
            await legacy.EnsureCollectionExistsAsync();

            ChatHistorySchema.EnsureColumns(dbPath, out _).Should().ContainSingle();
            ChatHistorySchema.EnsureColumns(dbPath, out var error).Should().BeEmpty(
                "第二次不能再改库：装配是高频路径");
            error.Should().BeNull();
        }
        finally { Cleanup(dir); }
    }
}
