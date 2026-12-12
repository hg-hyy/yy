using System.IO;
using System.Linq;
using Core.Context;
using Microsoft.Extensions.AI;

// ─────────────────────────────────────────────────────────────────────────────
// 审计阶段三第 9 条的门禁:窗口轮换 + 外部笔记索引(2026-11-18)
//
// 这条的失效方式是"信息静静消失":
// ① 轮换只丢不存 ⇒ 和硬截断没区别,只是多了一层好听的说法;
// ② 桩里的工具不存在 ⇒ 模型以为信息丢了,重新问用户或凭记忆编;
// ③ 切点被轮换改动 ⇒ 重新引入"聊到一半忘了前面";
// ④ 同一段内容重复归档 ⇒ 索引里两份一样的笔记,模型无法判断哪份算数.
// ─────────────────────────────────────────────────────────────────────────────

int pass = 0, fail = 0;

void Check(string name, bool ok, string hint = "")
{
    if (ok) { pass++; Console.WriteLine($"PASS {name}"); }
    else
    {
        fail++;
        Console.WriteLine($"FAIL {name}");
        if (!string.IsNullOrWhiteSpace(hint)) Console.WriteLine("     " + hint);
    }
}

string root = AppContext.BaseDirectory;
while (!File.Exists(Path.Combine(root, "TestStudio.slnx")) && root.Length > 3)
    root = Path.GetDirectoryName(root)!;

string Read(string rel) => File.ReadAllText(Path.Combine(root, rel));

var storeSrc = Read("src/Core/Context/ContextNoteStore.cs");
var rotationSrc = Read("src/Core/Context/WindowRotation.cs");
var providerSrc = Read("src/Agent/Providers/VectorChatHistoryProvider.cs");
var toolsSrc = Read("src/Agent/Tools/ContextNoteTools.cs");
var factoryTools = Read("src/Agent/Tools/AgentFactoryTools.cs");
var modeCatalog = Read("src/ChatModule/ViewModels/ChatModeCatalog.cs");
var routing = Read("src/Agent/Tools/ToolRoutingCatalog.cs");
var panel = Read("src/ChatModule/ViewModels/ChatPanelViewModel.cs");

var tempRoot = Path.Combine(Path.GetTempPath(), "ts-vcn-" + Guid.NewGuid().ToString("N")[..8]);
ContextNoteStore.RootOverride = tempRoot;

try
{
    Console.WriteLine("── ① 存储：信息不许消失 ───────────────────────────────────");

    var session = "gate-" + Guid.NewGuid().ToString("N")[..6];
    var text = string.Join("\n\n", Enumerable.Range(1, 20).Select(i => $"第 {i} 段：" + new string('x', 200)));

    var note = ContextNoteStore.Add(session, "早前排查", text, messages: 20);

    Check("N1 轮换出去的内容真的能读回原样", note is not null && ContextNoteStore.Read(session, note!.Id)!.Contains("第 20 段"));

    Check("N2 同一段内容重复归档是幂等的（id 由内容决定）",
        ContextNoteStore.Add(session, "早前排查", text)!.Id == note!.Id
        && ContextNoteStore.Index(session).Count == 1,
        "否则重启/重试会让索引里出现两份一样的笔记");

    Check("N3 笔记按会话隔离", ContextNoteStore.Read("other-session", note!.Id) is null);

    Check("N4 笔记体是原子替换（tmp + Move），索引是追加写",
        storeSrc.Contains(".tmp") && storeSrc.Contains("File.Move(tmp, path, overwrite: true)")
        && storeSrc.Contains("FileMode.Append"));

    Check("N5 保留期与上限都有界",
        storeSrc.Contains("RetentionDays = 30") && storeSrc.Contains("MaxNotesPerSession = 200")
        && storeSrc.Contains("MaxNoteChars = 200_000"));

    Console.WriteLine();
    Console.WriteLine("── ② 桩必须可执行 ──────────────────────────────────────────");

    var stub = WindowRotation.PersistIfWorthwhile([text], session, out var rotated);

    Check("N6 桩里给出 id、取回工具与纪律",
        stub is not null && stub!.Contains(rotated!.Id)
        && stub.Contains("ReadContextNote") && stub.Contains("不要凭记忆复述"),
        stub ?? "没有生成桩");

    Check("N7 桩本身受长度上限约束", stub!.Length <= WindowRotation.MaxStubChars + 1);

    Check("N8 太小就不转存（桩比内容贵）",
        WindowRotation.PersistIfWorthwhile(["很短"], session) is null
        && WindowRotation.MinDroppedChars >= 1000);

    Check("N9 没有会话键就不动（宁可少一份笔记，也不能写错会话）",
        WindowRotation.PersistIfWorthwhile([text], null) is null);

    Check("N10 桩里的工具**真的注册了**（否则那句话是谎言）",
        toolsSrc.Contains("ListContextNotes") && toolsSrc.Contains("ReadContextNote")
        && factoryTools.Contains("ContextNoteTools.ReadContextNote")
        && modeCatalog.Contains("\"ReadContextNote\"")
        && routing.Contains("\"ReadContextNote\"")
        && panel.Contains("\"ReadContextNote\""),
        "四处登记漏一处 ⇒ 模型拿不到它，只能回「信息已丢失」");

    Console.WriteLine();
    Console.WriteLine("── ③ 接缝：不动切点，只改被丢那段的下场 ────────────────────");

    static List<ChatMessage> History(int turns, int chars)
    {
        var list = new List<ChatMessage>();
        for (int i = 0; i < turns; i++)
        {
            list.Add(new ChatMessage(ChatRole.User, $"第 {i} 轮：" + new string('u', chars)));
            list.Add(new ChatMessage(ChatRole.Assistant, $"回答 {i}：" + new string('a', chars)));
        }
        return list;
    }

    var messages = History(20, 500);
    var without = Agent.Providers.VectorChatHistoryProvider.TrimToBudget(messages, 4_000);
    var with = Agent.Providers.VectorChatHistoryProvider.TrimToBudget(messages, 4_000, session);

    Check("N11 开启轮换后保留集与旧实现逐条相同（切点规则没被改）",
        with.Skip(1).Select(m => m.Text).SequenceEqual(without.Select(m => m.Text)),
        "切点变了 ⇒ 重新引入「聊到一半忘了前面」");

    Check("N12 只多一条桩，且在窗口头部",
        with.Count == without.Count + 1 && with[0].Text!.Contains("[窗口轮换]") && with[0].Role == ChatRole.User);

    Check("N13 没给会话键时行为与旧实现逐字一致（默认不改行为）",
        Agent.Providers.VectorChatHistoryProvider.TrimToBudget(messages, 4_000, null)
            .Select(m => m.Text).SequenceEqual(without.Select(m => m.Text)));

    Check("N14 调用点都把会话键传下去了（否则等于没接）",
        // ★ 2026-12-02：C2 之后调用点改成本地变量（先取一次 RotationKeyOf(state)，
        //   同时喂给"提前轮换"和"兜底裁剪"）。断言跟着改指向，别删：
        //   要钉的仍然是"传的是 RotationKeyOf(state) 的产物，不是 null"。
        System.Text.RegularExpressions.Regex.Matches(providerSrc, "var (logKey|key) = RotationKeyOf\\(state\\)").Count >= 2
        // ★ 2026-12-04（P1-6）：预算单位从字符改成 token 后，参数名是 `_tokenBudget`。
        //   断言跟着改指向 —— 要钉的仍然是"传的是 RotationKeyOf(state) 的产物，不是 null"，
        //   不是变量叫什么名字。
        && providerSrc.Contains("TrimToBudget(logRotated, _tokenBudget, logKey)")
        && providerSrc.Contains("TrimToBudget(rotated, _tokenBudget, key)")
        && providerSrc.Contains("RotateEarlyIfNeeded(fromLog, logKey)")
        && providerSrc.Contains("RotateEarlyIfNeeded(messages, key)"),
        "只有纯函数签名改了、调用点没传 ⇒ 功能永远不生效");

    // ★★★ 2026-11-30:写笔记的 key 与读笔记的 key 必须同源。
    //   旧实现写的是 state.SessionDbKey(桌面端=每个 Agent 实例新生成的 GUID),
    //   而 ContextNoteTools 按 AgentPlanMode.CurrentSessionId 读 ⇒ 笔记永远读不回来,
    //   桩里那句 "用 ReadContextNote 取回" 是死路,且每次重建 Agent 都留一个新目录。
    // ★★★ 2026-12-04：读取侧改成统一入口 AgentSessionScope.Effective（作用域优先、全局兜底）。
    //   断言随之更新：既要求"走统一入口"，也要求"不再直接读进程级静态"。
    Check("N17 轮换落点与工具读取同源（UI 会话 id），且仍回落 DB key",
        System.Text.RegularExpressions.Regex.IsMatch(providerSrc,
            @"RotationKeyOf\(State state\)\s*=>\s*_uiSessionIdProvider\?\.Invoke\(\)[^;]*state\.SessionDbKey")
        && toolsSrc.Contains("AgentSessionScope.Effective")
        && !toolsSrc.Contains("AgentPlanMode.CurrentSessionId"),
        "写成两套 key ⇒ 笔记写进一个谁也读不到的目录（本会话永远「还没有笔记」）");

    Check("N15 语义单测存在", File.Exists(Path.Combine(root, "Tests", "StudioTest", "ContextRotationTests.cs")));

    // ── ③ 取得到 / 取得准（2026-11-30）────────────────────────────
    // 轮换只解决"装得下":笔记上限 20 万字、窗口预算 1.2 万字,整份读回等于把省下的预算
    // 一次烧光。分页与检索是"这一步没做完,前面全白做"的两件。

    var paged = ContextNoteStore.ReadSlice(session, rotated!.Id, 0, 100);
    Check("N18 分页读可用，且回报 nextOffset",
        paged is not null && paged.Text.Length == 100 && paged.HasMore && paged.NextOffset == 100,
        "不给 nextOffset ⇒ 模型自己猜偏移,读到重复段落");

    var note2 = ContextNoteStore.Add(session, "端口排查", "部署时 4921 端口被占用，和上次是同一台机器");
    var hits = ContextNoteStore.Search(session, "4921 端口");
    Check("N19 关键词检索能定位到原文位置",
        note2 is not null && hits.Count > 0 && hits[0].Note.Id == note2!.Id
        && ContextNoteStore.ReadSlice(session, hits[0].Note.Id, hits[0].Offset, 40)!.Text.Contains("4921"),
        "只有列表没有检索 ⇒ 长会话等于让模型逐条翻笔记");

    // ★ 2026-11-30:会话 id 必须来自**运行作用域**,不能只靠进程级静态委托。
    //   Web 多会话并存时后构造的 Agent 会覆盖静态值 ⇒ 工具拿别人的 id 读笔记 = 跨用户看对话。
    // ★★★ 2026-12-04：取法收敛到 AgentSessionScope.Effective（作用域优先、全局兜底）。
    //   断言同时钉住「走统一入口」「不直接读静态」「流式入口也建作用域」三件事——
    //   只钉前两件的话，流式路径漏建作用域时门禁照样绿（那是 11-30 到 12-04 的真实状态）。
    var agentServiceSrc = Read("src/Agent/Services/AgentService.cs");
    Check("N22 会话 id 优先取运行作用域（AsyncLocal），静态委托只做回落",
        toolsSrc.Contains("AgentSessionScope.Effective")
        && !toolsSrc.Contains("AgentPlanMode.CurrentSessionId")
        && agentServiceSrc.Contains("AgentSessionScope.Use(")
        // ★ 2026-12-04（P0-2）：只剩一个 run 外壳，作用域**恰好一处**才完整覆盖
        && System.Text.RegularExpressions.Regex.Matches(agentServiceSrc, @"AgentSessionScope\.Use\(").Count == 1
        && File.Exists(Path.Combine(root, "src", "Core", "Models", "AgentSessionScope.cs")),
        "只读静态委托 ⇒ 多会话宿主里笔记会串会话；外壳丢了作用域 ⇒ 记账与授权静默退回全局");

    Check("N20 删除会话时笔记也清（否则「删干净了」是假的）",
        panel.Contains("ContextNoteStore.Purge"), "向量库/日志都清了,笔记还在磁盘上且仍能被读回");

    Check("N21 默认集版本跟着升（≥9）",
        int.TryParse(System.Text.RegularExpressions.Regex.Match(modeCatalog, @"DefaultToolsVersion\s*=\s*(\d+)").Groups[1].Value, out var v) && v >= 9,
        "不升 ⇒ 老配置永远看不到这两个工具");

    Console.WriteLine();
    Console.WriteLine($"汇总: {pass} PASS / {fail} FAIL");
    return fail == 0 ? 0 : 1;
}
finally
{
    try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
    ContextNoteStore.RootOverride = null;
}
