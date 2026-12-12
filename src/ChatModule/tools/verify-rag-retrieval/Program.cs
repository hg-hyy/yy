using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Agent.Rag;
using CommunityToolkit.VectorData.SqliteVec;
using Microsoft.Extensions.VectorData;
using Newtonsoft.Json.Linq;

/// <summary>
/// 检索质量回归集（2026-11-05）。
///
/// <para>改 chunk 大小 / 换 embedding 模型 / 调 rerank 阈值之后，跑一次看命中率有没有退化。
/// 10 条正例 + 1 条负例；负例（语料里没有的问题）必须「正确拒答」——
/// 配合 RerankMinScore 过滤，返回空才是对的行为。</para>
///
/// <para>用法：<c>dotnet run</c>。默认读产品部署目录的 config.json 与 rag.db；
/// 环境变量 <c>RAG_BIN</c> 可覆盖产品目录、<c>RAG_DB</c> 可单独覆盖库路径。</para>
/// </summary>
internal static class Probe
{
    /// <summary>产品部署目录（含 config.json / rag.db）。</summary>
    private static string Bin =>
        Environment.GetEnvironmentVariable("RAG_BIN")
        ?? @"C:\Users\Administrator\Desktop\TestStudio\src\TestStudio\bin\Debug\net10.0-windows10.0.19041.0\TestStudio";

    private sealed record Case(string Question, string[] ExpectAny);

    private static readonly Case[] Cases =
    [
        new("稳定性测试要连续跑多久",            ["稳定性测试方案", "稳定性测试报告"]),
        new("内存占用率的平均值是多少",          ["稳定性测试报告"]),
        new("安全漏洞的高危中危阈值",            ["安全测试方案"]),
        new("漏洞扫描用的是什么工具",            ["安全测试方案"]),
        new("性能测试的并发和响应时间指标",      ["性能测试方案"]),
        new("测试环境的服务器配置要求",          ["测试方案"]),
        new("点扫描吞吐量要求是多少",            ["英文规格片段"]),
        new("断网后本地数据缓存多久",            ["英文规格片段"]),
        new("账号连续登录失败几次会被锁定",      ["英文规格片段", "安全测试方案"]),
        new("客户现场环境测试结论",              ["客户现场", "现场环境"]),
        new("用户权限变更流程",                  []),   // 负例：语料里没有，期望"无命中"
    ];

    private static async Task Main()
    {
        Console.OutputEncoding = Encoding.UTF8;

        var bin = Bin;
        var cfg = JObject.Parse(File.ReadAllText(Path.Combine(bin, "config.json"), Encoding.UTF8));
        var embBase = (cfg["EmbeddingEndpoint"]?.ToString() ?? "").TrimEnd('/');
        var embModel = cfg["EmbeddingModel"]?.ToString() ?? "bge-m3";
        var rerankUrl = cfg["RerankEndpoint"]?.ToString() ?? "";
        var rerankModel = cfg["RerankModel"]?.ToString() ?? "bge-reranker";
        var minScore = cfg["RerankMinScore"]?.Value<double>() ?? 0.15;
        var topK = cfg["RerankTopK"]?.Value<int>() ?? 5;

        var dbPath = Environment.GetEnvironmentVariable("RAG_DB") ?? Path.Combine(bin, "rag.db");
        if (!File.Exists(dbPath))
        {
            Console.WriteLine($"找不到向量库：{dbPath}");
            Console.WriteLine("先启动产品让它建索引，或用 RAG_DB 指向别的库。");
            return;
        }

        var gen = new OpenAiEmbeddingGenerator(embBase + "/embeddings", embModel);
        var store = new SqliteVectorStore($"Data Source={dbPath}", new SqliteVectorStoreOptions { EmbeddingGenerator = gen });
        var col = store.GetCollection<Guid, DocumentationChunk>("documentation");

        var total = 0;
        await foreach (var _ in col.GetAsync(x => true, top: 100000)) total++;
        Console.WriteLine($"向量库：{dbPath}（{total} 块）  阈值 {minScore:F2}  topK {topK}");
        Console.WriteLine();

        var pass = 0;
        Console.WriteLine("| # | 问题 | 期望 | 结果 | top1 |");
        Console.WriteLine("|---|------|------|------|------|");

        for (var i = 0; i < Cases.Length; i++)
        {
            var c = Cases[i];
            var hits = new List<(string Source, string Text, double Score)>();

            await foreach (var h in col.SearchAsync(c.Question, 20, null, default))
                hits.Add((h.Record.SourceName ?? "", h.Record.Text ?? "", h.Score ?? 0));

            if (!string.IsNullOrWhiteSpace(rerankUrl) && hits.Count > 1)
                hits = await Rerank(rerankUrl, rerankModel, c.Question, hits);

            var kept = hits.Where(h => h.Score >= minScore).Take(topK).ToList();
            var top1 = kept.FirstOrDefault().Source ?? "（无）";

            bool ok;
            string verdict;

            if (c.ExpectAny.Length == 0)
            {
                ok = kept.Count == 0;
                verdict = ok ? "✓ 正确拒答" : $"✗ 应拒答却给了 {kept.Count} 段";
            }
            else
            {
                ok = kept.Any(h => c.ExpectAny.Any(e => h.Source.Contains(e, StringComparison.OrdinalIgnoreCase)));
                verdict = ok ? "✓" : "✗ 未命中";
            }

            if (ok) pass++;
            Console.WriteLine($"| {i + 1} | {c.Question} | {string.Join("/", c.ExpectAny)} | {verdict} | {top1} |");
        }

        Console.WriteLine();
        Console.WriteLine($"命中率：{pass}/{Cases.Length} = {pass * 100.0 / Cases.Length:F0}%");
    }

    private static async Task<List<(string Source, string Text, double Score)>> Rerank(
        string url, string model, string query, List<(string Source, string Text, double Score)> items)
    {
        try
        {
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(30) };
            var payload = JsonSerializer.Serialize(new
            {
                model,
                query,
                documents = items.Select(i => i.Text.Length > 160 ? i.Text[..160] : i.Text).ToArray(),
            });

            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json"),
            };
            using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var resp = await http.SendAsync(req, cts.Token);
            var body = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(body);

            return doc.RootElement.GetProperty("results").EnumerateArray()
                .Select(r => (Idx: r.GetProperty("index").GetInt32(), Score: r.GetProperty("relevance_score").GetDouble()))
                .Where(x => x.Idx >= 0 && x.Idx < items.Count)
                .OrderByDescending(x => x.Score)
                .Select(x => (items[x.Idx].Source, items[x.Idx].Text, x.Score))
                .ToList();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  （rerank 失败，用向量顺序：{ex.Message.Split('\n')[0]}）");
            return items;
        }
    }
}
