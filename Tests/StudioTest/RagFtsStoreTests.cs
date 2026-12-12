using Agent.Rag;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace StudioTest;

/// <summary>
/// RAG 的 BM25 一路（2026-12-04，调研报告 ②）。
///
/// <para><b>为什么不 mock</b>：这里的价值全在"BM25 与中文逐字预切配合起来能不能搜到精确标识符"。
/// 用真实 SQLite + 真实 FTS5 才测得出 —— mock 掉数据库等于什么都没验。</para>
/// </summary>
public class RagFtsStoreTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"ragfts_{Guid.NewGuid():N}.db");

    public RagFtsStoreTests() => RagFtsStore.EnsureSchema(_dbPath);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { if (File.Exists(_dbPath)) File.Delete(_dbPath); } catch { }
    }

    [Fact]
    public void Search_FindsChineseBySubstring()
    {
        RagFtsStore.Upsert(_dbPath,
        [
            ("接口文档", "登录接口超时 3000 毫秒后重试两次", "3.2 超时策略"),
            ("用例集", "针对网关断电场景的恢复验证", "用例 12"),
        ]);

        var hits = RagFtsStore.Search(_dbPath, "超时", 10);

        hits.Should().NotBeEmpty("中文按字预切后，任意子串都该能命中");
        hits[0].Source.Should().Be("接口文档");
        hits[0].Section.Should().Be("3.2 超时策略");
    }

    [Fact]
    public void Search_FindsExactIdentifier()
    {
        RagFtsStore.Upsert(_dbPath,
        [
            ("编译问题", "报错 CS0246 找不到类型或命名空间", null),
            ("环境说明", "需要 .NET 10 SDK", null),
        ]);

        // 这正是向量最弱、BM25 最强的一类查询
        var hits = RagFtsStore.Search(_dbPath, "CS0246", 10);

        hits.Should().ContainSingle();
        hits[0].Text.Should().Contain("CS0246");
    }

    [Fact]
    public void Search_MatchesCrossColumnPhrase()
    {
        // 「登录 3000」在原文里隔着空格与标点，逐字预切后 token 连续 ⇒ 短语能命中
        RagFtsStore.Upsert(_dbPath, [("表格", "| 登录 | 3000 |", null)]);

        RagFtsStore.Search(_dbPath, "登录 3000", 10).Should().NotBeEmpty();
    }

    [Fact]
    public void Search_ReturnsEmpty_WhenNothingMatches()
    {
        RagFtsStore.Upsert(_dbPath, [("doc", "完全无关的内容", null)]);

        RagFtsStore.Search(_dbPath, "量子纠缠", 10).Should().BeEmpty("没有假阳性");
    }

    [Fact]
    public void Upsert_IsIdempotent_ForSameText()
    {
        var row = ("doc", "同一段正文", (string?)null);

        RagFtsStore.Upsert(_dbPath, [row]);
        RagFtsStore.Upsert(_dbPath, [row]);

        RagFtsStore.Count(_dbPath).Should().Be(1, "同一 Source/Section/Text 只该有一条（ChunkKey 去重）");
    }

    [Fact]
    public void DeleteBySource_RemovesOnlyThatDocument()
    {
        RagFtsStore.Upsert(_dbPath,
        [
            ("a", "甲文档的内容", null),
            ("b", "乙文档的内容", null),
        ]);

        RagFtsStore.DeleteBySource(_dbPath, "a");

        RagFtsStore.Count(_dbPath).Should().Be(1);
        RagFtsStore.Search(_dbPath, "甲文档", 10).Should().BeEmpty();
        RagFtsStore.Search(_dbPath, "乙文档", 10).Should().NotBeEmpty();
    }

    [Fact]
    public void Search_OnMissingDatabase_ReturnsEmpty_InsteadOfThrowing()
    {
        // 旧索引没重建过 / FTS5 不可用时，检索必须退化成"只用向量"，不能把整次检索打挂
        var ghost = Path.Combine(Path.GetTempPath(), $"ghost_{Guid.NewGuid():N}.db");

        RagFtsStore.Search(ghost, "任意查询", 10).Should().BeEmpty();
        RagFtsStore.Count(ghost).Should().Be(0);
    }

    [Fact]
    public void Search_EmptyQuery_ReturnsEmpty()
    {
        RagFtsStore.Upsert(_dbPath, [("doc", "内容", null)]);

        RagFtsStore.Search(_dbPath, "", 10).Should().BeEmpty();
        RagFtsStore.Search(_dbPath, "   ", 10).Should().BeEmpty();
    }

    [Fact]
    public void KeyOf_IsStableAndDistinguishesSource()
    {
        var a = RagFtsStore.KeyOf("doc1", "s1", "同一段文字");
        var b = RagFtsStore.KeyOf("doc1", "s1", "同一段文字");
        var c = RagFtsStore.KeyOf("doc2", "s1", "同一段文字");

        a.Should().Be(b, "键必须稳定，否则增量索引会重复写");
        a.Should().NotBe(c, "不同来源的同名段落是两条记录");
    }
}
