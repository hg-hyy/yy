using Agent.Services;
using Microsoft.Agents.AI;
using System.Text;
using System.Text.RegularExpressions;

namespace Agent.Providers;

/// <summary>
/// 注入**应用级** SOP(<c>&lt;程序目录&gt;/TestStudio/SOP.md</c>),2026-11-18.
///
/// <para><b>为什么要单独一个 Provider,而不是继续用工作区的 <c>prompt_role.txt</c></b>:
/// 那份是**播种到工作区**的副本(<see cref="PromptService.LoadOrCreatePrompt"/> 只在文件不存在时写入),
/// 产品升级后老工作区永远读旧内容 —— 用户看到的是"新版本没生效".
/// 应用级 SOP 随产品发布,每轮现读,升级即生效,且不需要任何迁移.</para>
///
/// <para><b>为什么按段落注入而不是整份</b>:整份十几 KB,每轮全发既贵又会盖掉真正相关的段落
/// (模型会照着不相干的步骤硬走).这里复用 <see cref="PromptContextProvider.SelectSections"/>
/// 的两级兜底(精确 → 语义相近),判据只留一份.</para>
///
/// <para><b>与工作区 SOP 的关系</b>:应用级给"默认作业程序",工作区那份给"项目特有约定";
/// 冲突时以工作区为准(注入文本里写明).</para>
/// </summary>
public sealed class AppSopContextProvider : OnDemandContextProvider
{
    /// <summary>最多注入几段.三段起就已经接近"全发",而全发等于取消按需.</summary>
    public const int MaxSections = 3;

    /// <summary>注入预算(字符).超了就少放一段,不截半段.</summary>
    public const int MaxChars = 6000;

    /// <summary>
    /// 应用级段落的模糊兜底门槛(比工作区 SOP 的 0.15 更严).
    /// <para>0.25 ≈ 至少 3 个二元组重合:一段十来字的闲聊不该命中任何作业程序.</para>
    /// </summary>
    public const double AppFuzzyMinScore = 0.25;

    /// <summary>标题行里的关键词元数据分隔符:<c>### 标题 | keywords: a,b,c</c>.</summary>
    private static readonly Regex KeywordMarker =
        new(@"\|\s*keywords?\s*[:：]\s*(?<list>.+)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly string _path;
    private readonly object _gate = new();

    private List<PromptSection> _sections = [];
    private DateTime _stamp = DateTime.MinValue;
    private long _length = -1;

    public AppSopContextProvider(string? path = null)
        => _path = string.IsNullOrWhiteSpace(path) ? DefaultPath : path!;

    /// <summary>与 AGENTS.md 同根:<c>&lt;bin&gt;/TestStudio/SOP.md</c>.</summary>
    public static string DefaultPath =>
        Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "TestStudio", "SOP.md");

    public string FilePath => _path;

    protected override string[][] TriggerGroups => [];

    /// <summary>始终"参与"注入判断:没命中就返回空(零成本),不能因为不常从而整轮不评估.</summary>
    protected override bool AlwaysInject => true;

    protected override ValueTask<AIContext> ProvideAIContextAsync(
        InvokingContext context, CancellationToken ct = default)
    {
        try
        {
            var userText = ExtractUserText(context);

            // 工具循环里没有新的用户文本:不筛也不注入(全发=取消按需)
            if (string.IsNullOrWhiteSpace(userText)) return ValueTask.FromResult(new AIContext());

            var sections = LoadSections();
            if (sections.Count == 0) return ValueTask.FromResult(new AIContext());

            var (picked, fuzzy) = Select(userText, sections);
            if (picked.Count == 0) return ValueTask.FromResult(new AIContext());

            var text = Render(picked, fuzzy);
            return ValueTask.FromResult(string.IsNullOrWhiteSpace(text)
                ? new AIContext()
                : new AIContext { Instructions = text });
        }
        catch
        {
            // 注入失败绝不能影响发消息:这一层永远是"锦上添花"
            return ValueTask.FromResult(new AIContext());
        }
    }

    /// <summary>
    /// 先按段落自带的 <c>keywords:</c> 精确命中(数据驱动,加段落不用改代码),
    /// 没命中再走共用的语义兜底.返回 <c>Fuzzy=true</c> 表示是推测出来的.
    /// </summary>
    internal static (List<PromptSection> Sections, bool Fuzzy) Select(
        string userText, List<PromptSection> sections)
    {
        if (string.IsNullOrWhiteSpace(userText) || sections.Count == 0) return ([], false);

        var hit = new List<(PromptSection Section, int Hits)>();
        foreach (var section in sections)
        {
            int hits = section.Keywords.Count(k =>
                k.Length >= 2 && userText.Contains(k, StringComparison.OrdinalIgnoreCase));

            if (hits > 0) hit.Add((section, hits));
        }

        if (hit.Count > 0)
        {
            return (hit.OrderByDescending(h => h.Hits)
                        .ThenBy(h => sections.IndexOf(h.Section))   // 同分按文件顺序:结果可复现
                        .Take(MaxSections)
                        .Select(h => h.Section)
                        .ToList(), false);
        }

        // 复用工作区 SOP 的判据(严格 → 模糊),避免"两处各写一套,改一处必漂移".
        // 但**门槛更严**:应用级 SOP 有十来段、覆盖面宽,模糊假命中的代价比工作区高
        // ("今天天气怎么样"只因共用"怎么"两个字就命中一段).0.15 实测会误命中,这里要 0.25.
        var (fuzzy, isFuzzy) = PromptContextProvider.SelectSections(userText, sections);
        if (!isFuzzy) return ([], false);

        var strictEnough = fuzzy
            .Where(s => PromptContextProvider.ScoreSection(userText, s) >= AppFuzzyMinScore)
            .Take(MaxSections)
            .ToList();

        return (strictEnough, strictEnough.Count > 0);
    }

    /// <summary>渲染注入文本:标题 + 提示 + 命中段落,整体受 <see cref="MaxChars"/> 约束.</summary>
    internal static string Render(IReadOnlyList<PromptSection> sections, bool fuzzy)
    {
        var sb = new StringBuilder();
        sb.AppendLine("\n## 【TestStudio 应用级 SOP】");
        sb.AppendLine("以下是本轮命中的标准作业程序。它与工作区自己的 SOP 冲突时，**以工作区为准**。");

        if (fuzzy)
        {
            // 推测出来的段落必须自报家门,否则模型会把不相干的步骤也照走一遍
            sb.AppendLine("> [SOP 匹配] 以下段落是按语义相近推测的（非精确命中）。与当前任务不符就忽略其步骤。");
        }

        int appended = 0;
        foreach (var section in sections)
        {
            var block = "\n" + section.Content + "\n";

            // 放不下就少放一段:不要塞半段(半段的步骤比没有更危险)
            if (sb.Length + block.Length > MaxChars) break;
            sb.Append(block);
            appended++;
        }

        // 一段都放不下的极端情况(单段超预算):截断它,并明说被截断.
        // ★ 判据是"有没有放过段落",不是"当前文本长度"—— 头部提示本身就有几十字,
        //   用长度判会把刚写好的"推测"标注一起清掉(单测抓到过)。
        if (appended == 0 && sections.Count > 0)
        {
            sb.Clear();
            sb.AppendLine("\n## 【TestStudio 应用级 SOP】");
            var first = sections[0].Content;
            var keep = Math.Max(0, MaxChars - 200);
            sb.Append(first.Length <= keep ? first : first[..keep] + "\n…（本段过长已截断）");
        }

        return sb.ToString();
    }

    /// <summary>测试与门禁用:读一次磁盘(走同一套缓存规则,含"文件不存在 = 空").</summary>
    internal List<PromptSection> LoadSectionsForTests() => LoadSections();

    /// <summary>按 mtime + 长度缓存:文件不大,改完下一轮即生效,不做 watcher.</summary>
    private List<PromptSection> LoadSections()
    {
        lock (_gate)
        {
            try
            {
                var info = new FileInfo(_path);
                if (!info.Exists)
                {
                    _sections = [];
                    _stamp = DateTime.MinValue;
                    _length = -1;
                    return _sections;
                }

                if (info.LastWriteTimeUtc == _stamp && info.Length == _length) return _sections;

                _sections = Parse(File.ReadAllText(_path));
                _stamp = info.LastWriteTimeUtc;
                _length = info.Length;
                return _sections;
            }
            catch
            {
                return _sections;
            }
        }
    }

    /// <summary>
    /// 切段规则与工作区 SOP 一致:<c>### </c> 起一段;标题行末尾可带 <c>| keywords: a,b,c</c>.
    /// 关键词只在**匹配**时用,注入时从正文里去掉(那是元数据,不是给模型读的步骤).
    /// </summary>
    internal static List<PromptSection> Parse(string text)
    {
        var result = new List<PromptSection>();
        if (string.IsNullOrWhiteSpace(text)) return result;

        var parts = Regex.Split(text.Replace("\r\n", "\n"), @"(?=### )");
        foreach (var part in parts)
        {
            var content = part.Trim();
            if (!content.StartsWith("### ", StringComparison.Ordinal)) continue;   // 首个 ### 之前是说明,不注入

            var firstBreak = content.IndexOf('\n');
            var titleLine = (firstBreak < 0 ? content : content[..firstBreak]).Trim();
            var body = firstBreak < 0 ? "" : content[(firstBreak + 1)..].TrimEnd();

            var keywords = new List<string>();
            var marker = KeywordMarker.Match(titleLine);
            if (marker.Success)
            {
                keywords = marker.Groups["list"].Value
                    .Split([',', '，', ';', '；'], StringSplitOptions.RemoveEmptyEntries)
                    .Select(k => k.Trim())
                    .Where(k => k.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                titleLine = titleLine[..marker.Index].TrimEnd();
            }

            var title = titleLine[3..].Trim();
            if (title.Length == 0) continue;

            result.Add(new PromptSection
            {
                Title = title,
                Keywords = keywords,
                Content = body.Length == 0 ? titleLine : titleLine + "\n" + body,
            });
        }

        return result;
    }
}
