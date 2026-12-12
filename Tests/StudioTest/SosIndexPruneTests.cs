using System.Collections.Concurrent;
using Core.Models;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Tools.Services;
using Xunit;

namespace StudioTest;

/// <summary>
/// 同步的**删除**语义（2026-12-04）。
///
/// <para><b>补的是什么</b>：旧实现只对 <c>Files</c> 做 upsert、从不删 —— 服务端删掉的文件
/// 在本地**永远留着**，按文件名搜会命中"已经不在服务器上"的文件，点开是空的。
/// 正文索引跟着残留（<c>SosText.PruneText</c> 只在建正文索引时才跑，用户可能几个月不点）。</para>
///
/// <para><b>为什么用集合差而不是 126「已删文件列表」</b>：<c>GetFileList</c> 返回的是该目录
/// **当前全部文件**，所以"本地有、服务端清单没有"就是删除 —— 零额外请求，且能覆盖
/// "删了又 purge"（126 只列回收站里还没清掉的那些）。</para>
/// </summary>
[Collection("AppDataRoot")]
public class SosIndexPruneTests : IDisposable
{
    private readonly string _dbName = "test_prune_" + Guid.NewGuid().ToString("N")[..8];
    private readonly SosDbService _db = new();
    private readonly string _dbPath;

    public SosIndexPruneTests()
    {
        _db.Init(_dbName);
        _dbPath = Path.Combine(Core.Services.DataRoot.Resolve(), "SosCaches", _dbName + ".db");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { if (File.Exists(_dbPath)) File.Delete(_dbPath); } catch { }
    }

    private static ConcurrentBag<CachedFile> Bag(params string[] names)
    {
        var bag = new ConcurrentBag<CachedFile>();
        foreach (var n in names)
            bag.Add(new CachedFile { FileName = n, ParentPath = "$/p", Version = "1", Date = "2026-01-01" });
        return bag;
    }

    private static List<SosProjectNode> Folders() =>
    [
        new() { Name = "$/", FullPath = "$/", Level = 0 },
        new() { Name = "p", FullPath = "$/p", Level = 1 },
    ];

    private long Scalar(string sql)
    {
        using var conn = new SqliteConnection($"Data Source={_dbPath}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
    }

    [Fact]
    public async Task RemovedFiles_ArePruned_FromFilesAndTextIndex()
    {
        // 第一次同步：a / b / c
        await _db.SaveFullIndexToDbAsync(Folders(), Bag("a.docx", "b.docx", "c.docx"));

        // b 建过正文索引（模拟"已索引过，后来服务端把它删了"）
        await _db.PutTextRowsAsync(
        [
            new SosTextRow
            {
                ParentPath = "$/p", FileName = "b.docx", Version = "1", CheckInDate = "2026-01-01",
                Kind = "word", Body = "被删文件里的正文", Chars = 8, ExtVer = SosTextExtractor.ExtVer,
            },
        ]);

        Scalar("SELECT COUNT(*) FROM Files").Should().Be(3);
        Scalar("SELECT COUNT(*) FROM SosText").Should().Be(1);
        Scalar("SELECT COUNT(*) FROM SosTextFts").Should().Be(1);

        // 第二次同步：服务端只剩 a / c（b 被删了）
        await _db.SaveFullIndexToDbAsync(Folders(), Bag("a.docx", "c.docx"));

        Scalar("SELECT COUNT(*) FROM Files").Should().Be(2, "服务端删掉的文件必须从本地消失");
        Scalar("SELECT COUNT(*) FROM Files WHERE FileName='b.docx'").Should().Be(0);

        Scalar("SELECT COUNT(*) FROM SosText").Should().Be(0, "正文行要跟着删，否则按内容搜还能命中已删文件");
        Scalar("SELECT COUNT(*) FROM SosTextFts").Should().Be(0, "FTS 行按 rowid 关联，必须一起清");
    }

    [Fact]
    public async Task NoChange_KeepsEverything()
    {
        await _db.SaveFullIndexToDbAsync(Folders(), Bag("a.docx", "b.docx"));
        await _db.SaveFullIndexToDbAsync(Folders(), Bag("a.docx", "b.docx"));

        Scalar("SELECT COUNT(*) FROM Files").Should().Be(2, "没有变化时不该误删");
    }

    [Fact]
    public async Task NewAndChangedFiles_AreUpserted()
    {
        await _db.SaveFullIndexToDbAsync(Folders(), Bag("a.docx"));

        // a 改了版本 + 新增 b
        var bag = new ConcurrentBag<CachedFile>
        {
            new() { FileName = "a.docx", ParentPath = "$/p", Version = "2", Date = "2026-02-02" },
            new() { FileName = "b.docx", ParentPath = "$/p", Version = "1", Date = "2026-01-01" },
        };
        await _db.SaveFullIndexToDbAsync(Folders(), bag);

        Scalar("SELECT COUNT(*) FROM Files").Should().Be(2);
        Scalar("SELECT COUNT(*) FROM Files WHERE FileName='a.docx' AND Version='2'")
            .Should().Be(1, "版本变化要更新到最新");
    }

    [Fact]
    public async Task DifferentDirectory_SameFileName_IsNotPruned()
    {
        // 同名文件在不同目录是两条记录 —— 集合差必须按 (ParentPath, FileName) 算
        var first = new ConcurrentBag<CachedFile>
        {
            new() { FileName = "a.docx", ParentPath = "$/p", Version = "1", Date = "d" },
            new() { FileName = "a.docx", ParentPath = "$/q", Version = "1", Date = "d" },
        };
        await _db.SaveFullIndexToDbAsync(Folders(), first);

        var second = new ConcurrentBag<CachedFile>
        {
            new() { FileName = "a.docx", ParentPath = "$/q", Version = "1", Date = "d" },
        };
        await _db.SaveFullIndexToDbAsync(Folders(), second);

        Scalar("SELECT COUNT(*) FROM Files").Should().Be(1);
        Scalar("SELECT COUNT(*) FROM Files WHERE ParentPath='$/q'")
            .Should().Be(1, "另一个目录的同名文件不能连带删掉");
    }
}
