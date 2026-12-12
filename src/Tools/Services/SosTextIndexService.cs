using System.Diagnostics;
using Core.Interfaces;
using Core.Models;

namespace Tools.Services;

/// <summary>一轮正文索引的结果</summary>
public sealed class SosTextIndexReport
{
    public bool Ok { get; init; }
    public string Error { get; init; } = "";
    /// <summary>元数据索引里符合后缀的候选数</summary>
    public int Candidates { get; init; }
    /// <summary>本轮真正抽了正文的文件数</summary>
    public int Indexed { get; init; }
    /// <summary>版本没变、跳过重抽的文件数</summary>
    public int Skipped { get; init; }
    /// <summary>取文件或抽取失败的文件数</summary>
    public int Failed { get; init; }
    public long Chars { get; init; }
    /// <summary>清理掉的失效正文行（文件已被删除/移出范围）</summary>
    public int Pruned { get; init; }
    public double Seconds { get; init; }
    /// <summary>时间预算用完，剩余候选没抽</summary>
    public bool TimedOut { get; init; }
}

/// <summary>
/// 正文索引的编排：读候选 → 比对已索引版本 → 逐个取文件 → 抽正文 → 入库。
///
/// 慢是本质：SOS 协议没有「服务器端搜索」，只能把文件整个拉下来自己抽。
/// 所以做了三件事让它可以接受：
/// - **增量**：版本/签入日期/抽取算法版本都没变的文件直接跳过，不必重复拉；
/// - **一条连接跑完**：不在每个文件上重新建连+登录（那样 1000 个文件要多花 3000 次往返）；
/// - **分批入库**：每 20 个文件提交一次事务，中途失败不会把已抽的几百个全丢掉。
/// </summary>
public class SosTextIndexService
{
    private readonly ISosCommandService _sos;
    private readonly ISosDbService _db;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public SosTextIndexService(ISosCommandService sos, ISosDbService db)
    {
        _sos = sos;
        _db = db;
    }

    /// <summary>是否有一轮正在跑（同一时间只允许一轮，避免并发把服务器打爆）</summary>
    public bool IsRunning => _gate.CurrentCount == 0;

    private const int BatchSize = 20;

    private static string StampKey(string parentPath, string fileName)
        => (parentPath ?? "").TrimEnd('/') + "\u0001" + (fileName ?? "");

    private string _initedFor = "";

    /// <summary>
    /// 保证本地库指向当前配置的库。SosView 打开时才 Init，而 Agent 可能在任何页面下调用，
    /// 所以这里按 SafeIdentifier 补一次。
    ///
    /// ★ 不做「已 Init 过就跳过」的短路：用户可能在 SoS 界面切了库，这时配置变了而
    ///   本服务的记忆还停在旧库上，短路会让搜索查错库。Init 只是 Open + CREATE TABLE IF NOT EXISTS，
    ///   几毫秒的事，不值得为它冒查错库的风险。
    /// </summary>
    public void EnsureDb(string? dbId = null)
    {
        string id = string.IsNullOrWhiteSpace(dbId) ? (_sos.Config?.SafeIdentifier ?? "") : dbId;
        if (string.IsNullOrWhiteSpace(id)) return;

        _db.Init(id);
        _initedFor = id;
    }

    /// <summary>最近一次 EnsureDb 用的库标识（排查用）</summary>
    public string InitedFor => _initedFor;

    /// <summary>
    /// 建/更新正文索引。
    /// </summary>
    /// <param name="limit">本轮最多处理多少个候选（默认 1000，大库要跑多轮）</param>
    /// <param name="force">true 时忽略版本戳强制重抽（抽取算法升级后可用）</param>
    /// <param name="budgetSeconds">时间预算，超了就带上「未跑完」标记返回</param>
    public async Task<SosTextIndexReport> BuildAsync(
        int limit = 1000,
        bool force = false,
        int budgetSeconds = 1800,
        IProgress<string>? log = null,
        CancellationToken ct = default)
    {
        if (!_db.TextIndexAvailable)
            return new SosTextIndexReport
            {
                Ok = false,
                Error = "本地 SQLite 没有编译 FTS5，正文索引不可用（只能按文件名搜）",
            };

        if (!await _gate.WaitAsync(0, ct))
            return new SosTextIndexReport { Ok = false, Error = "已经有一轮正文索引在跑了" };

        var sw = Stopwatch.StartNew();
        try
        {
            // Agent 可能在任何页面下调用，本地库不保证已经 Init 过（SosView 打开时才 Init）
            EnsureDb();
            var candidates = await _db.GetTextCandidatesAsync(
                SosTextExtractor.SupportedExtensions, limit);

            if (candidates.Count == 0)
                return new SosTextIndexReport
                {
                    Ok = true,
                    Error = "本地元数据索引里还没有可抽正文的文件，先执行一次「同步索引 (Rsync)」",
                    Seconds = sw.Elapsed.TotalSeconds,
                };

            var stamps = await _db.GetTextStampsAsync();

            var todo = new List<SosTextCandidate>();
            foreach (var c in candidates)
            {
                if (force) { todo.Add(c); continue; }

                if (stamps.TryGetValue(StampKey(c.ParentPath, c.FileName), out var st)
                    && st.Version == (c.Version ?? "")
                    && st.CheckInDate == (c.CheckInDate ?? "")
                    && st.ExtVer == SosTextExtractor.ExtVer)
                    continue;

                todo.Add(c);
            }

            int skipped = candidates.Count - todo.Count;
            log?.Report($"候选 {candidates.Count} 个，待抽 {todo.Count} 个，已是最新 {skipped} 个");
            ct.ThrowIfCancellationRequested();

            var cfg = _sos.Config;
            SosWireClient? client = null;

            int indexed = 0, failed = 0;
            long chars = 0;
            bool timedOut = false;
            var batch = new List<SosTextRow>();

            async Task FlushAsync()
            {
                if (batch.Count == 0) return;
                var put = await _db.PutTextRowsAsync(batch);
                indexed += put.Put;
                chars += put.Chars;
                batch.Clear();
            }

            try
            {
                for (int i = 0; i < todo.Count; i++)
                {
                    var c = todo[i];
                    ct.ThrowIfCancellationRequested();

                    if (sw.Elapsed.TotalSeconds > budgetSeconds)
                    {
                        timedOut = true;
                        log?.Report($"时间预算（{budgetSeconds} 秒）用完，剩余 {todo.Count - i} 个留到下一轮");
                        break;
                    }

                    byte[] data;
                    try
                    {
                        client ??= SosWireClient.Open(cfg);
                        (data, _) = client.GetFile(c.ParentPath, c.FileName);
                    }
                    catch (Exception e)
                    {
                        // 连接断了就丢掉这条连接，下一个文件重连；本文件计入失败
                        try { client?.Dispose(); } catch { }
                        client = null;
                        failed++;
                        log?.Report($"  {c.ParentPath}/{c.FileName} 取文件失败：{e.Message}");
                        continue;
                    }

                    var (kind, body, note, error) = SosTextExtractor.Extract(c.FileName, data);
                    if (error.Length > 0 && body.Length == 0)
                        failed++;

                    batch.Add(new SosTextRow
                    {
                        ParentPath = c.ParentPath ?? "",
                        FileName = c.FileName ?? "",
                        Version = c.Version ?? "",
                        CheckInDate = c.CheckInDate ?? "",
                        Kind = kind,
                        Size = data.LongLength,
                        Chars = body.Length,
                        Body = body,
                        Note = note,
                        Error = error,
                        ExtVer = SosTextExtractor.ExtVer,
                    });

                    if (batch.Count >= BatchSize) await FlushAsync();

                    if ((i + 1) % 50 == 0 || i == todo.Count - 1)
                        log?.Report($"  [{i + 1}/{todo.Count}] 已抽 {indexed + batch.Count} 个");
                }
            }
            finally
            {
                try { client?.Dispose(); } catch { }
            }

            await FlushAsync();

            int pruned = await _db.PruneTextAsync();
            sw.Stop();

            var stats = await _db.GetTextStatsAsync();
            log?.Report($"正文索引完成：入库 {indexed} 个（{chars} 字），失败 {failed} 个，"
                      + $"清理失效 {pruned} 个；库里共 {stats.Files} 个文件 / {stats.Chars} 字");

            return new SosTextIndexReport
            {
                Ok = true,
                Candidates = candidates.Count,
                Indexed = indexed,
                Skipped = skipped,
                Failed = failed,
                Chars = chars,
                Pruned = pruned,
                Seconds = sw.Elapsed.TotalSeconds,
                TimedOut = timedOut,
            };
        }
        catch (OperationCanceledException)
        {
            return new SosTextIndexReport { Ok = false, Error = "已取消", Seconds = sw.Elapsed.TotalSeconds };
        }
        catch (Exception e)
        {
            return new SosTextIndexReport
            {
                Ok = false,
                Error = $"{e.GetType().Name}: {e.Message}",
                Seconds = sw.Elapsed.TotalSeconds,
            };
        }
        finally
        {
            _gate.Release();
        }
    }
}
