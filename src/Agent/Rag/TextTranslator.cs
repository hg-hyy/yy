using Core.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Agent.Rag;

/// <summary>入库前翻译的参数（由 ConfigModel 投影）。</summary>
public sealed class TranslateOptions
{
    /// <summary>chat/completions 完整地址。</summary>
    public string Endpoint { get; init; } = "";

    public string ApiKey { get; init; } = "";

    /// <summary>翻译模型名（如 hy-mt2）。</summary>
    public string Model { get; init; } = "hy-mt2";

    public int TimeoutSeconds { get; init; } = 60;

    /// <summary>英文字母占比达到多少才判定为"需要翻译"（默认 0.3）。</summary>
    public double MinEnglishRatio { get; init; } = 0.3;

    /// <summary>单份文档最多翻译多少字（默认 2000，按 0.15s/字 约 5 分钟）。</summary>
    public int MaxCharsPerDoc { get; init; } = 2000;

    public bool IsUsable => !string.IsNullOrWhiteSpace(Endpoint) && !string.IsNullOrWhiteSpace(Model);
}

/// <summary>
/// 入库前把英文块译成中文（2026-11-05）。
///
/// <para><b>为什么值得做</b>：向量检索是"同语言更相近"的——中文问题去检索英文段落，相似度天然偏低。
/// 现场文档里混着英文规格、英文截图说明、厂商手册时，直接入库会出现"明明有这段，却检索不到"。
/// 先把它们译成中文再嵌入，等于把语料统一到用户提问的语言。</para>
///
/// <para><b>只翻英文块</b>：中英混排的技术段落（比如带英文术语的中文句子）不该整体翻译——
/// 会把本来准确的中文表述重写一遍，反而引入偏差。所以用"字母占比 + 中文字符少"两个条件判定。</para>
///
/// <para><b>失败降级</b>：翻译失败就用原文入库，绝不因为翻译不可用把文档丢掉。</para>
/// </summary>
public static class TextTranslator
{
    private static readonly HttpClient Http = new(new HttpClientHandler { UseProxy = false })
    {
        Timeout = TimeSpan.FromMinutes(3),
    };

    /// <summary>
    /// 判定这段文本"主要是英文"：字母里拉丁字母占比高、同时几乎没有中文。
    /// 中文技术文档里夹几个英文词不会命中（中文字符数远超字母数）。
    /// </summary>
    public static bool LooksEnglish(string text, double minRatio = 0.3)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;

        var cjk = 0;
        var latin = 0;
        var letters = 0;

        foreach (var ch in text)
        {
            if (ch >= 0x4E00 && ch <= 0x9FFF) cjk++;
            else if ((ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z')) latin++;

            if (char.IsLetter(ch)) letters++;
        }

        if (letters < 20) return false;                       // 太短（型号、缩写）不翻

        // ★ 2026-11-05：阈值从 0.2 收到 0.02。中文技术文档里夹大量英文术语（CVE 编号、
        //   OPC DA、字段名）时，旧的 0.2 会把整份中文报告判成英文，白翻 60 秒还超时。
        //   现在要求"几乎没有中文"，只有真正的英文文档才会命中。
        if (cjk > Math.Max(5, letters * 0.02)) return false;
        return latin / (double)letters >= Math.Max(0.5, minRatio);
    }

    /// <summary>译成中文；失败/未配置返回 null（调用方保留原文）。</summary>
    public static async Task<string?> TranslateToChineseAsync(
        TranslateOptions options, string text, CancellationToken ct = default)
    {
        if (options == null || !options.IsUsable || string.IsNullOrWhiteSpace(text)) return null;

        try
        {
            // 中文输出通常比英文长，max_tokens 按字符数给足，避免被截断成半句
            var maxTokens = Math.Clamp(text.Length * 2 + 256, 512, 8000);

            var payload = new
            {
                model = options.Model,
                temperature = 0.1,
                max_tokens = maxTokens,
                messages = new object[]
                {
                    new
                    {
                        role = "user",
                        content = "Translate the following segment into Chinese, without additional explanation.\n\n" + text,
                    },
                },
            };

            using var req = new HttpRequestMessage(HttpMethod.Post, options.Endpoint)
            {
                Content = new StringContent(Newtonsoft.Json.JsonConvert.SerializeObject(payload),
                    Encoding.UTF8, "application/json"),
            };
            if (!string.IsNullOrWhiteSpace(options.ApiKey))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.ApiKey);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(10, options.TimeoutSeconds)));

            using var resp = await Http.SendAsync(req, timeoutCts.Token);
            var body = await resp.Content.ReadAsStringAsync(timeoutCts.Token);

            if (!resp.IsSuccessStatusCode)
            {
                Core.Services.LogService.Instance.AddLog("RAG",
                    $"翻译失败 {(int)resp.StatusCode}，该块保留原文：{(body.Length > 150 ? body[..150] : body)}", "warning");
                return null;
            }

            var jo = JObject.Parse(body);
            var content = jo["choices"]?[0]?["message"]?["content"]?.ToString();

            // 模型偶尔会带"译文："前缀或整段解释，做个最小清理
            if (!string.IsNullOrWhiteSpace(content))
            {
                content = content!.Trim();
                foreach (var prefix in new[] { "译文：", "翻译：", "中文译文：" })
                    if (content.StartsWith(prefix, StringComparison.Ordinal))
                        content = content[prefix.Length..].TrimStart();
            }

            return string.IsNullOrWhiteSpace(content) ? null : content;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Core.Services.LogService.Instance.AddLog("RAG",
                $"翻译超过 {options.TimeoutSeconds}s，该块保留原文", "warning");
            return null;
        }
        catch (Exception ex)
        {
            Core.Services.LogService.Instance.AddLog("RAG", $"翻译异常，该块保留原文：{ex.Message}", "warning");
            return null;
        }
    }
}
