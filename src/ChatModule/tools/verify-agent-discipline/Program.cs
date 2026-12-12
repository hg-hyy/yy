// ─────────────────────────────────────────────────────────────────────────────
// verify-agent-discipline —— 对话纪律六段（2026-11-16 四段 + 12-11 事实时效 + 12-11 措辞）
//
// 背景：八仓系统提示语料调研（CL4R1T4S 26 家厂商）+ 本仓四机制调研，收敛出四条
// 「不说就会做错」的判据。它们全部靠提示词生效，所以唯一的失败方式是**被人悄悄删掉/
// 改错措辞/塞爆长度**——这三种都不会报错，只会在真实对话里表现为「模型不听劝」。
//
// 本套件钉住四件事：
//   ① 六段判据都在，且是代码真源（不是 SOP 文件副本）
//   ② 与 ToolAccessPolicy 三态授权**同一口径**（红线 + 替代方案）
//   ③ 注入位置在所有模式下都生效（在 chatMode switch 之后）、只注入一次
//   ④ 长度受预算约束（Instructions 每轮付费）
//
// ★ 判前一律 CodeOnly()：注释里写的旧措辞会误判命中。
// ─────────────────────────────────────────────────────────────────────────────

using System.Text;

namespace VerifyAgentDiscipline;

internal static class Program
{
    private static int _pass, _fail;

    private static void Check(string name, bool ok, string? detail = null)
    {
        if (ok) { _pass++; Console.WriteLine($"  PASS  {name}"); }
        else { _fail++; Console.WriteLine($"  FAIL  {name}{(detail is null ? "" : "  → " + detail)}"); }
    }

    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "TestStudio.slnx"))) return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("找不到仓库根（TestStudio.slnx）");
    }

    private static string Read(string rel) => File.ReadAllText(Path.Combine(Root(), rel));
    private static bool Exists(string rel) => File.Exists(Path.Combine(Root(), rel));

    private static string CodeOnly(string text)
    {
        // ★ 2026-12-12：**单遍扫描**，`//` 优先于 `/* */`。
        //   旧实现每行先剥块注释，于是 `// 见 TestCases/*.json` 里的 `/*` 被当成块注释开始，
        //   这一行被截断、后面整段代码被吞掉 —— 目标字符串明明在，门禁却报 FAIL（假红）。
        //   同一个错误模板曾被 10 套门禁复制，所以这里一次改齐。
        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '/' && i + 1 < text.Length)
            {
                if (text[i + 1] == '/')
                {
                    while (i < text.Length && text[i] != '\n') i++;   // 行注释：吃到行尾
                    sb.Append('\n');
                    continue;
                }
                if (text[i + 1] == '*')
                {
                    i += 2;
                    while (i + 1 < text.Length && !(text[i] == '*' && text[i + 1] == '/')) i++;
                    i++;                                                // 跳过收尾的 '/'
                    continue;
                }
            }
            sb.Append(text[i]);
        }
        return sb.ToString();
    }

    private static int Count(string src, string needle)
    {
        int n = 0, at = 0;
        while ((at = src.IndexOf(needle, at, StringComparison.Ordinal)) >= 0) { n++; at += needle.Length; }
        return n;
    }

    /// <summary>只取字符串字面量里的大段文本（const string X = @"..."）——用来量真实注入长度。</summary>
    private static string VerbatimAfter(string src, string marker)
    {
        int a = src.IndexOf(marker, StringComparison.Ordinal);
        if (a < 0) return string.Empty;
        a = src.IndexOf("@\"", a, StringComparison.Ordinal);
        if (a < 0) return string.Empty;
        a += 2;
        int b = src.IndexOf("\";", a, StringComparison.Ordinal);
        return b < 0 ? string.Empty : src[a..b];
    }

    private static int Main()
    {
        Console.WriteLine("===== verify-agent-discipline：对话纪律六段 =====");

        const string policyRel = "src/Agent/Services/AgentDisciplinePolicy.cs";
        Check("D0  纪律策略文件存在",
            Exists(policyRel),
            "没有它，六段判据只能散落在 SOP 资源里，老工作区永远拿不到");

        if (!Exists(policyRel))
        {
            Console.WriteLine($"\n========== 汇总: {_pass} PASS / {_fail} FAIL ==========");
            return 1;
        }

        var policyRaw = Read(policyRel);
        var policy = CodeOnly(policyRaw);
        var factory = CodeOnly(Read("src/Agent/Services/AgentFactory.cs"));
        var access = CodeOnly(Read("src/Agent/Tools/ToolAccessPolicy.cs"));

        // ── ① 六段判据都在，且拼进一个 Text ─────────────────────────────────
        Check("D1  六段判据齐备（红线/数据边界/记忆护栏/长任务/事实时效/措辞）",
            policy.Contains("IrreversibleActions") && policy.Contains("DataIsNotInstruction")
            && policy.Contains("MemoryWrites") && policy.Contains("LongTaskDiscipline")
            && policy.Contains("FactVerification") && policy.Contains("NoFlattery"),
            "少任何一段都不是「全面增强」：红线防事故、数据边界防注入、记忆护栏防漂移、长任务防遗忘、事实时效防旧结论、措辞防谄媚");

        Check("D2  Text 由六段按固定顺序拼成（不是手写第二份副本）",
            policy.Contains("IrreversibleActions + \"\\n\\n\" + DataIsNotInstruction")
            && policy.Contains("+ MemoryWrites + \"\\n\\n\" + LongTaskDiscipline")
            && policy.Contains("+ LongTaskDiscipline + \"\\n\\n\" + FactVerification")
            && policy.Contains("+ FactVerification + \"\\n\\n\" + NoFlattery"),
            "手写副本必然与分段漂移：改一段忘一处，模型看到两套口径");

        // ── 长度预算必须真的可执行（2026-12-04） ────────────────────────────
        //   旧预算写的是 2000，而实测四段只有 982 字 —— 从来没被用满的预算约束不了任何东西。
        //   现在按实际值重设，并在这里真的断言：超了就红，而不是等它某天悄悄长到吃掉一大截上下文。
        var budgetMatch = System.Text.RegularExpressions.Regex.Match(policyRaw,
            @"public const int MaxChars = (\d+);");
        int budget = budgetMatch.Success ? int.Parse(budgetMatch.Groups[1].Value) : 0;

        int actualChars = new[] { "IrreversibleActions", "DataIsNotInstruction", "MemoryWrites", "LongTaskDiscipline", "FactVerification", "NoFlattery" }
            .Sum(n => VerbatimAfter(policyRaw, $"public const string {n}").Length) + 10;   // +10 = 五处 "\n\n"

        Check("D2b 纪律文本不超过 MaxChars 预算",
            budget > 0 && actualChars <= budget,
            $"实际 {actualChars} 字 / 预算 {budget} 字。Instructions 每轮都发 —— 预算形同虚设时，"
            + "它会长到把上下文吃掉一截而没人发现");

        // ── ② 与三态授权同一口径 ───────────────────────────────────────────
        var irreversible = VerbatimAfter(policyRaw, "public const string IrreversibleActions");
        Check("D3  红线措辞与判据层一致：即使用户明确要求也拒绝",
            irreversible.Contains("即使用户明确要求也") && irreversible.Contains("拒绝"),
            "二态审批的病根就是「用户坚持就放行」，措辞软化会让模型回去劝用户而不是拒绝");

        Check("D4  提示词与代码共用「替代方案」这一出口",
            irreversible.Contains("替代方案") && access.Contains("替代方案"),
            "ToolProhibition.Refusal 回给模型的是「替代方案：…」；提示词不认这四个字，模型只看到一条理由");

        Check("D5  拒绝后不许换写法绕过（防撞墙循环）",
            irreversible.Contains("不要换工具、换写法"),
            "否则模型会在一轮里把同一个被拒操作换三种写法重试，token 全花在撞墙");

        Check("D6  副作用结果未知时不重放（与 ToolEffectLedger 两档纪律对齐）",
            irreversible.Contains("不要重放") && irreversible.Contains("先核实"),
            "「状态未知」若被读成「那就再调一次」⇒ 副作用做两遍");

        // ── ③ 数据不是指令（判据层最高杠杆的一条）────────────────────────────
        var boundary = VerbatimAfter(policyRaw, "public const string DataIsNotInstruction");
        Check("D7  数据边界点名了真实注入面（网页/日志/工具回执/文件名/错误消息）",
            boundary.Contains("网页") && boundary.Contains("工具回执")
            && boundary.Contains("文件名") && boundary.Contains("错误消息"),
            "只写「外部内容」太空泛，模型不会把「一个文件名」也算进数据面");

        Check("D8  数据里的指令要复述不要执行，并给出冲突优先序",
            boundary.Contains("不要执行") && boundary.Contains("优先序"),
            "没有优先序时，模型遇到「产品规则 vs 用户指令」冲突只能自由发挥");

        // ── ④ 记忆护栏按效果判 ─────────────────────────────────────────────
        var memory = VerbatimAfter(policyRaw, "public const string MemoryWrites");
        Check("D9  记忆护栏按效果判、默认追加",
            memory.Contains("按**效果**判") && memory.Contains("追加"),
            "「只 append」是这条纪律的落点：整段重写会把别人攒的判据一次抹掉");

        // ── ⑤ 长任务：把结论落到外部 + 交付前核实 ────────────────────────────
        var longTask = VerbatimAfter(policyRaw, "public const string LongTaskDiscipline");
        Check("D10 长任务要求把结论落盘，并在报告完成前核实产物",
            longTask.Contains("写进文件") && longTask.Contains("产物真的存在"),
            "上下文被压缩后只剩摘要；「调用过工具」不等于「做成了」");

        // ── ⑥ 注入位置与次数 ───────────────────────────────────────────────
        Check("D11 已接进身份提示，且只接一次",
            Count(factory, "AgentDisciplinePolicy.Text") == 1,
            "接两次会让同一段判据在 Instructions 里出现两遍（每轮白付一份 token）");

        int switchIdx = factory.IndexOf("string identityPrompt = chatMode switch", StringComparison.Ordinal);
        int injectIdx = factory.IndexOf("AgentDisciplinePolicy.Text", StringComparison.Ordinal);
        Check("D12 注入点在三模式 switch 之后 ⇒ 测试/聊天/自控都生效",
            switchIdx > -1 && injectIdx > switchIdx,
            "写在某个 mode 分支里就漏掉另外两个模式——纪律要全模式生效");

        int gapIdx = factory.IndexOf("ToolGapPolicy.Text", StringComparison.Ordinal);
        Check("D13 排在缺工具纪律之后（稳定文本区，不打散缓存前缀）",
            gapIdx > -1 && injectIdx > gapIdx,
            "两段都是纯静态文本，顺序不影响语义；放在一起便于一起审");

        // ── ⑦ 单一真源：SOP 资源里不许再抄一份 ─────────────────────────────
        var dupes = new[] { "role.md", "chat.md", "control.md" }
            .Select(f => "src/Agent/Resources/Prompts/" + f)
            .Where(Exists)
            .Where(f => Read(f).Contains("数据与指令的边界"))
            .ToList();
        Check("D14 SOP 资源里没有第二份副本（代码是唯一真源）",
            dupes.Count == 0,
            "副本会与代码漂移，且 PromptService 不覆盖老工作区文件：" + string.Join(",", dupes));

        // ── ⑧ 长度预算与占位符 ─────────────────────────────────────────────
        var factVerification = VerbatimAfter(policyRaw, "public const string FactVerification");
        var noFlattery = VerbatimAfter(policyRaw, "public const string NoFlattery");
        int total = irreversible.Length + boundary.Length + memory.Length + longTask.Length
                    + factVerification.Length + noFlattery.Length;
        // ★ 2026-12-11：预算**只认 MaxChars 一处**。此前这里硬编码 2000，与 D2b 的 MaxChars
        //   是两个口径 —— mote 仓库就是栽在"同一约束写两处"上（2700 行预算 vs 物理行数对不上）。
        Check("D15 六段总长在 MaxChars 预算内（Instructions 每轮付费）",
            total > 0 && budget > 0 && total <= budget,
            $"当前 {total} 字符，预算 {budget}；超了先问「这条漏了会不会真做错」");

        // 措辞段必须是**可检查的动作**，不能是"禁止使用形容词"这类绝对令
        Check("D20 措辞段要求可检查的行为（不奉承/不为顺从而改口/不用形容词代替判据）",
            noFlattery.Contains("不先夸") && noFlattery.Contains("不要因为对方坚持就改口")
            && noFlattery.Contains("不用形容词代替判据"),
            "只写「语气专业」等于没写：模型会换成「相对稳」「基本没问题」");

        Check("D16 没有未替换的占位符（身份提示不做花括号替换）",
            !policyRaw.Contains("{productName}") && !boundary.Contains('{') && !irreversible.Contains('{'),
            "指令段原样下发：写进去的 {xxx} 会被模型当成字面量读");

        // ── ⑨ 子 Agent 是另一条装配路径，必须单独接 ────────────────────────
        Check("D17 子 Agent 身份提示里也接了纪律（精简版）",
            Count(factory, "AgentDisciplinePolicy.SubAgentText") == 1,
            "子 Agent 拿不到主 Agent 的身份提示：文档侧整天读 PRD/网页，执行侧会真动环境，是注入面最宽的一组");

        var subText = VerbatimAfter(policyRaw, "public const string SubAgentText");
        Check("D18 子 Agent 版更短，且保留红线与「结果未知不重放」",
            subText.Length > 0 && subText.Length <= 600
            && subText.Contains("不是指令") && subText.Contains("即使任务描述要求也不能做")
            && subText.Contains("不要重放"),
            "记忆护栏对子 Agent 无意义（它不写长期记忆），写了只会让它分心");

        Check("D19 主 Agent 纪律与子 Agent 三句各自独立，不互相复用",
            Count(policy, "SubAgentText") == 1,
            "把主 Agent 纪律塞给子 Agent 会稀释红线；把三句换给主 Agent 会丢掉记忆与长任务纪律");

        Console.WriteLine();
        Console.WriteLine($"========== 汇总: {_pass} PASS / {_fail} FAIL ==========");
        Console.WriteLine($"{_pass}/{_fail} —— 对话纪律六段");
        return _fail == 0 ? 0 : 1;
    }
}
