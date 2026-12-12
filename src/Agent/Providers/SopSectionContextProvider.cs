using Agent.Services;
using Microsoft.Agents.AI;
using System.Text;

namespace Agent.Providers;

/// <summary>
/// 按用户问题筛出来的 SOP 段落 —— 从 <see cref="PromptContextProvider"/> 拆出来的**易变段**.
///
/// <para><b>为什么要拆(审计 K1,2026-11-15)</b>:Provider 链返回的
/// <c>AIContext.Instructions</c> 是按**注册顺序拼接**成 system 段的
/// (<c>AIContext.InvokingCoreAsync</c> 的 <c>a + "\n" + b</c>),而前缀缓存是**前缀**匹配:
/// 第 3 段变了,第 1,2 段照样命中;第 1 段变了,后面全废.</para>
///
/// <para>旧实现里,"角色定义(稳定)"和"按问题筛的 SOP 段落(每问都变)"挤在同一个
/// Provider 里,而它排在链**第一位** ⇒ 每问都从第一个 token 开始失效,
/// 后面十几个 Provider 攒的稳定前缀一次都用不上.这就是"明明排好了顺序,缓存还是不命中"的根因.</para>
///
/// <para>拆开后:链首的 <see cref="PromptContextProvider"/> 只输出稳定部分,
/// 本类放在链尾,变化的代价只落在自己这一段.</para>
/// </summary>
public sealed class SopSectionContextProvider : OnDemandContextProvider
{
    private readonly PromptContextProvider _source;

    public SopSectionContextProvider(PromptContextProvider source)
        => _source = source ?? throw new ArgumentNullException(nameof(source));

    protected override string[][] TriggerGroups => [];

    /// <summary>始终注入:即使没匹配到段落,也要给一行"未匹配"提示(否则模型以为不用按 SOP 走).</summary>
    protected override bool AlwaysInject => true;

    protected override ValueTask<AIContext> ProvideAIContextAsync(
        InvokingContext context, CancellationToken ct = default)
    {
        var (_, sections) = _source.BuildSections();
        if (sections.Count == 0) return ValueTask.FromResult(new AIContext());

        var userText = ExtractUserText(context);

        // 没有用户文本(首轮之外的工具循环里很常见):不筛,也不注入 ——
        // 注入全量段落等于把"按需"退化成"全发",token 反而更贵.
        if (string.IsNullOrWhiteSpace(userText)) return ValueTask.FromResult(new AIContext());

        var sb = new StringBuilder();

        // ★★★ 2026-11-17:两级兜底(精确 → 语义相近 → 段落索引),见 PromptContextProvider.SelectSections.
        var (matched, fuzzy) = PromptContextProvider.SelectSections(userText, sections);

        if (matched.Count == 0)
        {
            // 一段都没中:给"索引"而不是一句"未匹配".差别在于模型知不知道"这里有规矩".
            sb.Append(PromptContextProvider.BuildSectionIndex(sections));
            return ValueTask.FromResult(new AIContext { Instructions = sb.ToString() });
        }

        if (fuzzy)
        {
            // 推测出来的段落必须自报家门:不标的话模型会把它当"精确命中的 SOP",
            // 于是把不相干的步骤也照走一遍(比不注入更糟).
            sb.AppendLine("\n> [SOP 匹配] 以下是按语义相近推测出来的段落（非精确命中）。"
                        + "若与当前任务不符，请忽略其步骤，按通用测试原则操作。");
        }

        foreach (var section in matched)
            sb.AppendLine("\n" + section.Content);

        return ValueTask.FromResult(new AIContext { Instructions = sb.ToString() });
    }
}
