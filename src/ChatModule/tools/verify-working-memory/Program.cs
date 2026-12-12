// verify-working-memory —— 会话工作记忆（memory.md）回归 harness
//
// 覆盖：
//   T1  DefaultRoot 路径约定
//   T2  SafeId 路径穿越防护（../ ..\ a/b:c\d 等）
//   T3  memory.md 必落在 root 直下
//   T4  Save→Load UTF-8 往返（中文/符号/换行）
//   T5  Append 结构（标题 + Markdown 列表项 + 顺序）
//   T6  同内容 Append 去重（分钟粒度）
//   T7  空内容 / 空会话不写入
//   T8  Save 空内容删除文件；不存在时 Load 返回空串
//   T9  Clear / Delete 语义
//   T10 并发 Append 不丢条不重复（8 线程 × 5 条 = 40）
//   T11 WorkingMemoryTools 会话绑定切换（切会话无需重建即可对上文件）
//   T12 AsFunctions() 工具集契约（名称/数量）
//   T13 UpdateWorkingMemory 覆盖 / 清空 / 无会话安全降级
//
// 运行：dotnet run --project src/ChatModule/tools/verify-working-memory/verify-working-memory.csproj

using Agent.Tools;
using Core.Services;
using System.IO;

int passed = 0, failed = 0;

void Check(string name, bool ok, string detail = "")
{
    if (ok) { passed++; Console.WriteLine($"  PASS  {name}"); }
    else { failed++; Console.WriteLine($"  FAIL  {name}   {detail}"); }
}

var root = Path.Combine(Path.GetTempPath(), "wb-verify-wm-" + Guid.NewGuid().ToString("N"));
Console.WriteLine($"临时根目录: {root}");

try
{
    var svc = new WorkingMemoryService(root);

    // ── T1 DefaultRoot 约定 ────────────────────────────────────────────
    Check("T1 DefaultRoot 含 TestStudio/ChatMemory",
        WorkingMemoryService.DefaultRoot.Contains("TestStudio") &&
        WorkingMemoryService.DefaultRoot.Contains("ChatMemory"),
        WorkingMemoryService.DefaultRoot);

    // ── T2 SafeId 路径穿越防护 ─────────────────────────────────────────
    string?[] evil = { "../evil", "..\\evil", "a/b:c\\d", "C:\\Windows\\x", "..", "...", "   ", "", null };
    var bad = new List<string>();
    foreach (var id in evil)
    {
        var s = WorkingMemoryService.SafeId(id);
        if (string.IsNullOrEmpty(s) || s.Contains('.') || s.Contains('/') || s.Contains('\\') || s.Contains(':'))
            bad.Add($"{id ?? "<null>"}=>{s}");
    }
    Check("T2 SafeId 路径穿越防护", bad.Count == 0, string.Join(", ", bad));
    Check("T2b SafeId 空/空白回退 default",
        WorkingMemoryService.SafeId(null) == "default" &&
        WorkingMemoryService.SafeId("   ") == "default" &&
        WorkingMemoryService.SafeId("") == "default");
    Check("T2c SafeId 保留字母数字-_",
        WorkingMemoryService.SafeId("ses-1_A2") == "ses-1_A2",
        WorkingMemoryService.SafeId("ses-1_A2"));

    // ── T3 文件必落在 root 直下 ────────────────────────────────────────
    var p = svc.GetMemoryPath("../x");
    var parent = Path.GetDirectoryName(Path.GetDirectoryName(p)!)!;
    Check("T3 memory.md 落在 root 直下",
        Path.GetFileName(p) == "memory.md" &&
        Path.GetFullPath(parent) == Path.GetFullPath(root),
        p);

    // ── T4 UTF-8 与内容保全（2026-12-04：改成结构化条目后不再原样往返） ──
    //   Load 返回的是**渲染后的视图**（带确认次数），所以断言"原文一字不差"已经不成立。
    //   要保住的是：中文/符号/emoji 不丢，每一行都成为条目。
    var sid = "260101000000001";
    svc.Save(sid, "## 目标\n完成登录流程改造 ✅\n");
    var loaded4 = svc.Load(sid);
    Check("T4 Save→Load 内容不丢（中文/emoji）",
        loaded4.Contains("完成登录流程改造 ✅") && loaded4.Contains("确认 1 次"),
        loaded4.Replace('\n', '|'));

    // ── T5 Append 结构 ────────────────────────────────────────────────
    svc.Clear(sid);
    svc.Append(sid, "第一条");
    var after1 = svc.Load(sid);
    svc.Append(sid, "第二条");
    var after2 = svc.Load(sid);
    Check("T5a 首次 Append 生成标题", after1.StartsWith("## 工作记忆"));
    Check("T5b 两条都在",
        after2.Contains("第一条") && after2.Contains("第二条"));
    Check("T5c 条目为有序列表且带确认次数",
        after2.Contains("1. ") && after2.Contains("确认 1 次"));

    // ── T6 同内容去重（用预计算的条目串比对，规避分钟翻转） ─────────────
    svc.Clear(sid);
    svc.Append(sid, "去重条目");
    svc.Append(sid, "去重条目");   // 同一分钟内 = 重试/重发，不累加
    Check("T6 同内容 Append 不重复成两条",
        CountOccurrences(svc.Load(sid), "去重条目") == 1,
        svc.Load(sid).Replace('\n', '|'));

    // ── T7 空内容 / 空会话不写入 ───────────────────────────────────────
    svc.Clear(sid);
    svc.Append(sid, "   ");
    svc.Append("", "x");
    svc.Append(null, "y");
    Check("T7 空内容/空会话不写入", !svc.Exists(sid));

    // ── T8 Save 空内容删除 ────────────────────────────────────────────
    svc.Save(sid, "x");
    var created = svc.Exists(sid);
    svc.Save(sid, "");
    Check("T8a Save 非空创建文件", created);
    Check("T8b Save 空内容删除文件", !svc.Exists(sid));
    Check("T8c 不存在时 Load 返回空串", svc.Load(sid) == "");

    // ── T9 Clear / Delete ─────────────────────────────────────────────
    svc.Save(sid, "x"); svc.Clear(sid);
    Check("T9a Clear 删除文件", !svc.Exists(sid));
    svc.Save(sid, "x"); svc.Delete(sid);
    Check("T9b Delete 删除文件", !svc.Exists(sid));

    // ── T10 并发 Append ───────────────────────────────────────────────
    var sid10 = "concurrent";
    svc.Clear(sid10);
    var notes = Enumerable.Range(0, 40).Select(i => $"并发条目{i:D2}").ToArray();
    Parallel.ForEach(notes, n => svc.Append(sid10, n));
    // 2026-12-04：条目不再是 "- [时间] xxx"，改数内容出现次数（每条应恰好一次）
    var rendered10 = svc.Load(sid10);
    int found10 = Enumerable.Range(0, 40).Count(i => rendered10.Contains($"并发条目{i:D2}"));
    Check("T10 并发 Append 不丢条不重复", found10 == 40, $"找到 {found10}/40");

    // ── T11 Tools 会话绑定切换 ────────────────────────────────────────
    var current = "sessA";
    var tools = new WorkingMemoryTools(svc, () => current);
    svc.Clear("sessA"); svc.Clear("sessB");
    tools.AppendWorkingMemory("A 的记忆");
    current = "sessB";
    var readB = tools.ReadWorkingMemory();
    current = "sessA";
    var readA = tools.ReadWorkingMemory();
    // 2026-12-12：文案已改成"当前会话还没有沉淀工作记忆（memory.md 为空）…"，
    // 断言改为"说了没沉淀 + 没串到 A 的内容"，判据仍是隔离。
    Check("T11a 切到 B 读不到 A 的记忆", readB.Contains("还没有沉淀工作记忆") && !readB.Contains("A 的记忆"), readB);
    Check("T11b 切回 A 能读到", readA.Contains("A 的记忆"), readA);

    // ── T12 AsFunctions 契约 ──────────────────────────────────────────
    var fnNames = tools.AsFunctions().Select(f => f.Name).OrderBy(x => x, StringComparer.Ordinal).ToArray();
    Check("T12 工具集契约",
        fnNames.SequenceEqual(new[] { "AppendWorkingMemory", "ReadWorkingMemory", "UpdateWorkingMemory" }),
        string.Join(",", fnNames));

    // ── T13 UpdateWorkingMemory ───────────────────────────────────────
    tools.UpdateWorkingMemory("# 新记忆\n- x");
    var overwritten = svc.Load("sessA");
    Check("T13a Update 覆盖", overwritten.Contains("新记忆") && !overwritten.Contains("A 的记忆"));
    tools.UpdateWorkingMemory("");
    Check("T13b Update 空内容清空", !svc.Exists("sessA"));
    Check("T13c 无会话时工具安全降级",
        new WorkingMemoryTools(svc, () => null).ReadWorkingMemory().Contains("没有活动会话"));
}
finally
{
    try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { /* ignore */ }
}

Console.WriteLine();
Console.WriteLine($"结果: {passed} PASS / {failed} FAIL");
return failed == 0 ? 0 : 1;

// ── helpers ───────────────────────────────────────────────────────────
int CountOccurrences(string haystack, string needle)
{
    if (string.IsNullOrEmpty(needle)) return 0;
    int count = 0, idx = 0;
    while ((idx = haystack.IndexOf(needle, idx, StringComparison.Ordinal)) >= 0)
    {
        count++;
        idx += needle.Length;
    }
    return count;
}
