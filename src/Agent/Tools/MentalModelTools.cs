using Core.Services;
using Microsoft.Extensions.AI;
using System.ComponentModel;
using System.Text;

namespace Agent.Tools;

/// <summary>
/// 常驻答案（mental model）的读写工具（2026-12-05，调研报告 ⑤）。
///
/// <para><b>为什么还要工具</b>：注入已经每轮给了精简版（只有结论与次数），
/// 但"我凭什么这么认为"需要证据 —— 那部分放在工具里按需读，避免每轮都占 token。</para>
/// </summary>
public sealed class MentalModelTools
{
    private readonly WorkingMemoryService _memory;

    public MentalModelTools(WorkingMemoryService memory)
        => _memory = memory ?? new WorkingMemoryService();

    public IEnumerable<AIFunction> AsFunctions()
    {
        yield return AIFunctionFactory.Create(ReadMentalModels);
        yield return AIFunctionFactory.Create(RefreshMentalModels);
        yield return AIFunctionFactory.Create(ScanRepeatedQuestions);
    }

    [Description("读这个项目的「常驻答案」完整清单（含每条被几个会话确认过、证据来源）。"
               + "回答「这个项目怎么构建 / 用户偏好什么 / 有什么已知坑」这类问题前先看它，"
               + "通常不必再去检索或读文件。")]
    public string ReadMentalModels()
    {
        var entries = MentalModelService.Load();
        if (entries.Count == 0)
            return "还没有常驻答案。它会从跨会话反复确认过的工作记忆里自动提纯；"
                 + "也可以先 AppendWorkingMemory 记下结论，确认几次后调用 RefreshMentalModels。";

        var sb = new StringBuilder();
        sb.AppendLine(MentalModelService.Render(entries));
        sb.AppendLine("### 证据");
        foreach (var e in entries)
        {
            sb.Append("· ").AppendLine(e.Text);
            if (e.Evidence.Count > 0)
                sb.Append("  来源：").AppendLine(string.Join("、", e.Evidence));
        }
        return sb.ToString();
    }

    [Description("扫描反复出现的提问，产出「常驻答案候选」清单（写文件供人审，不直接进常驻答案）。"
               + "为什么不当场升级：现有记忆里的回答混着失败日志与客套话，"
               + "自动升级成每轮注入的事实比没有更糟。")]
    public string ScanRepeatedQuestions()
    {
        try
        {
            var all = _memory.LoadAllEntries().ToList();
            var candidates = MentalModelService.ExtractRepeatedQuestions(all);

            if (candidates.Count == 0)
                return $"扫描了 {all.Count} 条记忆，没有在 ≥2 个会话里重复出现的提问"
                     + "（问法差异会把同一件事拆成不同句子，这是常态）。";

            var md = MentalModelService.RenderCandidates(candidates);
            var path = Path.Combine(WorkingMemoryService.DefaultRoot, "mental-model-candidates.md");
            try { File.WriteAllText(path, md, Encoding.UTF8); } catch { }

            return $"扫描 {all.Count} 条记忆，找到 {candidates.Count} 个反复提问，已写入 {path}。"
                 + $"最热的：{candidates[0].Question}（{candidates[0].Sessions} 个会话 × {candidates[0].Times} 次）";
        }
        catch (Exception ex)
        {
            return $"扫描失败：{ex.Message}";
        }
    }

    [Description("重新提纯常驻答案（扫描最近的工作记忆，把跨会话反复确认过的结论升级为常驻答案）。"
               + "整理完记忆、或发现常驻答案过时之后调用。开销很小，但不必每轮调。")]
    public string RefreshMentalModels()
    {
        try
        {
            var entries = MentalModelService.Refresh(_memory);
            return entries.Count == 0
                ? "提纯完成：没有条目同时满足「跨 2 个以上会话」且「累计确认 3 次」。"
                : $"提纯完成：{entries.Count} 条常驻答案。";
        }
        catch (Exception ex)
        {
            return $"提纯失败：{ex.Message}";
        }
    }
}
