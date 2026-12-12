using System.Collections.Concurrent;
using System.Text;
using Core.Models;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Tools.Services;
using Xunit;

namespace StudioTest;

/// <summary>
/// 端到端：真实 SOS → 同步 → 建正文索引 → 搜索 → 模拟服务端删除 → 搜索消失。
///
/// <para><b>为什么用真实库</b>：这条链路的每一环（协议取树、下载、抽取、FTS5 建索引、删除清理）
/// 都可能单独"看起来正常"而组合起来不对。mock 出来的树和文件无法暴露"删了但索引还在"这类问题。</para>
/// </summary>
/// <remarks>
/// 标记 <c>LiveSos</c>：这条要连真实 SOS 服务器。**默认不跑**
/// （全量回归用 <c>-notrait Category=LiveSos</c>）——
/// 它验证的是"抽取/索引/删除整条链路在真库上成立"，属于**改完手动跑一次**的验证，
/// 放进每次回归只会让 CI 依赖内网可达性，而且并行时容易撞到服务端连接上限（实测超时）。
/// </remarks>
[Collection("AppDataRoot")]
[Trait("Category", "LiveSos")]
public class SosSyncSearchE2ETests : IDisposable
{
    private const string Server = "192.168.5.19:7555";
    private const string User = "huangyuanyuan";
    private const string Pass = "111111";
    private const string Alias = "1.产品研发";
    private const string Dir = "$/07测试部/02 经验萃取";
    private const string Pptx = "260320_汽油调合惠州项目&海南产品测试阶段性复盘_经验萃取_魏峰.pptx";

    private readonly string _dbName = "test_e2e_" + Guid.NewGuid().ToString("N")[..8];
    private readonly SosDbService _db = new();
    private readonly string _dbPath;

    public SosSyncSearchE2ETests()
    {
        _db.Init(_dbName);
        _dbPath = Path.Combine(Core.Services.DataRoot.Resolve(), "SosCaches", _dbName + ".db");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { if (File.Exists(_dbPath)) File.Delete(_dbPath); } catch { }
    }

    [Fact]
    public async Task SyncThenSearchThenDelete()
    {
        _db.TextIndexAvailable.Should().BeTrue("本机 SQLite 需要编译 FTS5");

        var cfg = new SosConfig { Server = Server, Alias = Alias, Name = User, Password = Pass };
        using var c = SosWireClient.Open(cfg, 60000);

        // ── 1. 树一次拉回（新逻辑）：按父路径分组 ──
        var all = c.GetProjectTree("$/");
        all.Should().NotBeEmpty();

        var treeIndex = all
            .Where(n => !string.IsNullOrEmpty(n.Parent))
            .GroupBy(n => n.Parent, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Select(n => n.Name).ToList(), StringComparer.OrdinalIgnoreCase);

        treeIndex.Should().ContainKey("$/", "根节点下必须有一级目录，否则递归根本下不去");

        // ── 2. 目录清单 ──
        var files = c.GetFileList(Dir);
        files.Should().NotBeEmpty();

        var folders = new List<SosProjectNode>
        {
            new() { Name = "$/", FullPath = "$/", Level = 0 },
            new() { Name = "07测试部", FullPath = "$/07测试部", Level = 1 },
            new() { Name = "02 经验萃取", FullPath = Dir, Level = 2 },
        };

        ConcurrentBag<CachedFile> Bag(IEnumerable<SosFileRow> rows)
        {
            var b = new ConcurrentBag<CachedFile>();
            foreach (var f in rows)
                b.Add(new CachedFile { FileName = f.Name!, ParentPath = Dir, Version = f.Version, Date = f.Date });
            return b;
        }

        // ── 3. 第一次同步（全量清单） ──
        await _db.SaveFullIndexToDbAsync(folders, Bag(files));
        (await CountFiles()).Should().Be(files.Count);

        // ── 4. 给那个有讲稿的 pptx 建正文索引 ──
        var (data, _) = c.GetFile(Dir, Pptx);
        var extracted = SosTextExtractor.Extract(Pptx, data);
        extracted.Error.Should().BeEmpty();
        extracted.Body.Should().Contain("魏峰");

        await _db.PutTextRowsAsync(
        [
            new SosTextRow
            {
                ParentPath = Dir, FileName = Pptx,
                Version = files.First(f => f.Name == Pptx).Version,
                CheckInDate = files.First(f => f.Name == Pptx).Date,
                Kind = "ppt", Body = extracted.Body, Chars = extracted.Body.Length,
                Note = extracted.Note, Error = "", ExtVer = SosTextExtractor.ExtVer,
            },
        ]);

        // ── 5. 搜索：讲稿里的词能命中 ──
        var hit = await _db.SearchTextAsync("魏峰", Dir, 10);
        hit.Hits.Should().NotBeEmpty("正文索引建好后，按内容搜必须能命中");
        hit.Hits[0].FileName.Should().Be(Pptx);

        // ── 6. 模拟服务端删掉这个 pptx（第二次同步只给其余文件） ──
        var remaining = files.Where(f => f.Name != Pptx).ToList();
        await _db.SaveFullIndexToDbAsync(folders, Bag(remaining));

        (await CountFiles()).Should().Be(remaining.Count, "服务端删掉的文件必须从 Files 里消失");

        // ── 7. 搜索：必须搜不到了（否则用户会点开一个"已不存在"的结果） ──
        var after = await _db.SearchTextAsync("魏峰", Dir, 10);
        after.Hits.Should().BeEmpty("正文索引必须跟着删除一起清掉");

        // 记录一份可读结果，便于人工复核
        var sb = new StringBuilder();
        sb.AppendLine($"树节点 {all.Count}，一级目录 {treeIndex["$/"].Count} 个");
        sb.AppendLine($"{Dir} 文件 {files.Count} 个");
        sb.AppendLine($"抽取：{extracted.Body.Length} 字，备注 {extracted.Body.Split('\n').Count(l => l.TrimStart().StartsWith("> 备注："))} 处");
        sb.AppendLine($"删除前搜索「魏峰」命中 {hit.Hits.Count} 条；删除后 {after.Hits.Count} 条");
        Directory.CreateDirectory(@"C:\temp");
        File.WriteAllText(@"C:\temp\e2e-result.txt", sb.ToString(), new UTF8Encoding(false));
    }

    private async Task<long> CountFiles()
    {
        await Task.Yield();
        using var conn = new SqliteConnection($"Data Source={_dbPath}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM Files";
        return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
    }
}
