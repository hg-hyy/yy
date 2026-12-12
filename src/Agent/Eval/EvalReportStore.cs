using Core.Services;
using System.Text;
using System.Text.Json;

namespace Agent.Eval;

/// <summary>
/// 评测报告的历史存档（2026-12-08，G14-A）。
///
/// <para><b>要解决的</b>：<see cref="EvalService.RunAsync"/> 跑完只 <c>return EvalDigestText.Build(report)</c>
/// —— 一行都不落盘。于是"这次比上次好还是差"永远回答不了，产品优势也就讲不出来。
/// <see cref="EvalReport"/> 本来就是全字段可序列化的，缺的只是写文件这一步。</para>
///
/// <para><b>文件名带指纹前 8 位</b>（<c>20261208-074500-a1b2c3d4.json</c>）：
/// 光看时间戳不知道那次跑的是什么环境；带上指纹前缀，列表里一眼能看出
/// "这两次是同环境可比"还是"换了模型"。</para>
///
/// <para><b>为什么不存数据库</b>：报告是"跑一次产一份"的不可变文件，量级是每周几份到几十份。
/// 目录 + json 足够，而且用户能直接拷走/对比/贴进交接文档 —— 这比查询灵活更重要。</para>
/// </summary>
public static class EvalReportStore
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>报告目录（数据根下，不受重装影响；<c>eval</c> 已在迁移白名单里）。</summary>
    public static string Root => Path.Combine(DataRoot.Resolve(), "eval", "reports");

    /// <summary>一份存档的概要（列表用，不加载 Cases/Metrics 明细）。</summary>
    public sealed record Summary(
        string Id, DateTime At, string Fingerprint, string Env,
        int Cases, int Runs, int Passed, double SuccessRate, double AvgElapsedMs);

    /// <summary>
    /// 存一份报告，返回它的 id（= 文件名去掉 .json）。
    /// <para><b>绝不抛</b>：存不下最多是"这次没法跟下次比"，不该让评测本身失败。</para>
    /// </summary>
    public static string? Save(EvalReport report)
    {
        try
        {
            if (report is null) return null;

            Directory.CreateDirectory(Root);

            var fp = report.Fingerprint.Length > 8 ? report.Fingerprint[..8] : report.Fingerprint;
            if (string.IsNullOrWhiteSpace(fp)) fp = "nofp";

            var id = $"{report.At:yyyyMMdd-HHmmss}-{fp}";
            var path = Path.Combine(Root, id + ".json");

            // 同一秒内跑两次（单条用例重跑）会撞名：加序号而不是覆盖 ——
            // 覆盖等于静默丢掉前一次的分数，那正是这个类要防的事。
            var seq = 1;
            while (File.Exists(path))
                path = Path.Combine(Root, $"{id}-{seq++}.json");

            File.WriteAllText(path, JsonSerializer.Serialize(report, Json), new UTF8Encoding(false));
            return Path.GetFileNameWithoutExtension(path);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>历史报告（新的在前）。</summary>
    public static IReadOnlyList<Summary> List(int max = 50)
    {
        var result = new List<Summary>();

        try
        {
            if (!Directory.Exists(Root)) return result;

            // ★★★ 必须比较**去掉扩展名**的文件名。
            //   带 `.json` 比较时，`.`(0x2E) 大于 `-`(0x2D) ⇒ `abcde.json` 会排在
            //   `abcde-1.json` 之前，而后者才是后跑的（同一秒内重跑会加 -1 后缀）。
            //   表现是"最新的一份被当成最旧的"—— 单元测试抓到的就是这个。
            var files = Directory.GetFiles(Root, "*.json")
                .OrderByDescending(f => Path.GetFileNameWithoutExtension(f), StringComparer.Ordinal)
                .Take(max <= 0 ? 50 : max);

            foreach (var file in files)
            {
                var report = Read(file);
                if (report is null) continue;

                result.Add(new Summary(
                    Path.GetFileNameWithoutExtension(file),
                    report.At,
                    report.Fingerprint,
                    report.Env,
                    report.Cases.Count,
                    report.Runs,
                    report.Passed,
                    report.SuccessRate,
                    report.AvgElapsedMs));
            }
        }
        catch { /* 列不出来就返回已收集的 */ }

        return result;
    }

    /// <summary>按 id 读一份报告。<c>id</c> 只允许文件名（防 <c>../</c> 穿越）。</summary>
    public static EvalReport? Load(string? id)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(id)) return null;

            var name = id.Trim();
            if (name.IndexOfAny(['/', '\\', ':']) >= 0) return null;

            var path = Path.Combine(Root, name + ".json");
            return File.Exists(path) ? Read(path) : null;
        }
        catch { return null; }
    }

    /// <summary>最近一份（基线对比的默认对象）。</summary>
    public static EvalReport? Latest() => List(1) is { Count: > 0 } list ? Load(list[0].Id) : null;

    private static EvalReport? Read(string path)
    {
        try { return JsonSerializer.Deserialize<EvalReport>(File.ReadAllText(path), Json); }
        catch { return null; }
    }
}
