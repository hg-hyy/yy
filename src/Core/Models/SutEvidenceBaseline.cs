using System.Text;
using Newtonsoft.Json;

namespace Core.Models;

/// <summary>
/// ★ 被测系统**实机取证基线**（2026-10-29）。
///
/// 为什么需要：
///   实测发现"照需求/架构文档写断言"会大量失真——本次针对两个在运行系统校订架构文档时，
///   16 条差异里有 5 条直接导致用例断言不成立（菜单名、列名、单位、缺失模块…）。
///   因此**用例生成必须以实机取证为基线**，文档只作参考。
///
/// 内容：每个功能页的真实文案快照 + 结构快照 + 取证时间 + 目标地址。
/// 消费方：① 用例/方案生成提示词注入；② 用例基线留痕（用例可回溯"当时页面长什么样"）。
/// </summary>
public class SutEvidenceBaseline
{
    /// <summary>被测系统地址。</summary>
    [JsonProperty("targetUrl")]
    public string TargetUrl { get; set; } = "";

    /// <summary>取证时间（基线有时效，页面一改就过期）。</summary>
    [JsonProperty("collectedAt")]
    public DateTime CollectedAt { get; set; } = DateTime.Now;

    /// <summary>取证来源说明（谁在什么环境取的）。</summary>
    [JsonProperty("source")]
    public string Source { get; set; } = "";

    /// <summary>★ 基线版本号（每次采集递增；用例/方案产物记录所用版本，便于回溯）。</summary>
    [JsonProperty("version")]
    public int Version { get; set; }

    /// <summary>★ 内容指纹（页面文案变化即变；用来判断基线是否过期）。</summary>
    [JsonProperty("hash")]
    public string Hash { get; set; } = "";

    /// <summary>页面级取证。</summary>
    [JsonProperty("pages")]
    public List<EvidencePage> Pages { get; set; } = new();

    public bool IsEmpty => Pages == null || Pages.Count == 0;

    /// <summary>
    /// 生成注入给 AI 的"实机事实基线"文本。
    /// 规则导向：**断言只能用这里出现的真实文案**，不许照文档臆造。
    /// </summary>
    public string ToPromptBlock(int maxPages = 40, int maxCharsPerPage = 1200)
    {
        if (IsEmpty)
        {
            return @"【实机取证基线】尚未采集。
★ 生成用例时禁止臆造页面文案与列名：若目标系统文案未知，断言一律使用**结构性/可观测语义**
  （如：页面存在数据表格、存在分页统计、存在查询按钮、某列存在），禁止写具体中文关键字断言。";
        }

        var sb = new StringBuilder();
        sb.AppendLine("【实机取证基线】★ 以下是被测系统的**真实页面事实**，由自动化取证工具实测采集。");
        sb.AppendLine($"目标：{TargetUrl}　取证时间：{CollectedAt:yyyy-MM-dd HH:mm:ss}　来源：{Source}");
        sb.AppendLine("★ 铁律：断言里出现的页面文字/列名/按钮名**只能来自下面这份基线**；");
        sb.AppendLine("  文档与基线冲突时以基线为准；基线里没有的能力不要写进用例（那是需求缺口，应另行提单）。");

        int n = 0;
        foreach (var p in Pages.Take(maxPages))
        {
            if (n++ > 0) sb.AppendLine();
            sb.AppendLine($"■ 页面：{p.MenuPath}{(string.IsNullOrEmpty(p.Url) ? "" : $"（{p.Url}）")}");
            if (!string.IsNullOrWhiteSpace(p.TextSnapshot))
            {
                var t = p.TextSnapshot.Replace("\r", " ").Replace("\n", " | ");
                if (t.Length > maxCharsPerPage) t = t[..maxCharsPerPage] + "…";
                sb.AppendLine($"  可见文案：{t}");
            }
            if (!string.IsNullOrWhiteSpace(p.StructureSnapshot))
            {
                var t = p.StructureSnapshot.Replace("\r", " ").Replace("\n", " | ");
                if (t.Length > maxCharsPerPage) t = t[..maxCharsPerPage] + "…";
                sb.AppendLine($"  结构要点：{t}");
            }
            if (!string.IsNullOrWhiteSpace(p.Note))
                sb.AppendLine($"  备注：{p.Note}");
        }

        if (Pages.Count > maxPages)
            sb.AppendLine($"（其余 {Pages.Count - maxPages} 个页面略）");

        return sb.ToString();
    }
}

/// <summary>单页取证。</summary>
public class EvidencePage
{
    /// <summary>菜单路径（如「数据查询→点位查询」）。</summary>
    [JsonProperty("menuPath")]
    public string MenuPath { get; set; } = "";

    /// <summary>页面地址。</summary>
    [JsonProperty("url")]
    public string Url { get; set; } = "";

    /// <summary>页面可见文案快照。</summary>
    [JsonProperty("textSnapshot")]
    public string TextSnapshot { get; set; } = "";

    /// <summary>页面结构快照（控件/列/按钮清单）。</summary>
    [JsonProperty("structureSnapshot")]
    public string StructureSnapshot { get; set; } = "";

    /// <summary>人工备注（如"该页无搜索框"）。</summary>
    [JsonProperty("note")]
    public string Note { get; set; } = "";
}
