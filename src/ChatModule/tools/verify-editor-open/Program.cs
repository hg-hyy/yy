// verify-editor-open —— 「对话创建文件 → 编辑器打开」竞态修复的回归 harness
//
// 背景缺陷：create_file 写盘后直接 Publish(OpenRawFileEvent)，是一次性广播；
// 编辑器（ScenarioViewModel/MonacoView）尚未构造时订阅者为空 → 事件被静默丢弃
// → 表现为「创建了但没打开 / 时好时坏」。
//
// 修复：PendingEditorOpenStore 把请求变成有状态登记 —— 「快路径事件 + 慢路径兜底消费」
// 互补，不变量 = 只要 Request 过且未被 Complete/Clear，消费者一旦就绪就必然恰好打开一次。
//
// 覆盖：
//   T1  初始无 pending
//   T2  Request → HasPending / Peek
//   T3  Request(null/空白) 撤销登记
//   T4  消费者未就绪时 TryConsume 不消费、请求保留（修复的核心不变量）
//   T5  消费者就绪时 TryConsume 恰好消费一次
//   T6  Complete 仅匹配时销账（不误清新请求）
//   T7  后写覆盖先写
//   T8  Clear
//   T9  并发 Request/TryConsume 不产生重复或鬼值
//   T10 真实竞态时序：Request→多次未就绪→就绪，恰好打开一次
//
// 运行：dotnet run --project src/ChatModule/tools/verify-editor-open/verify-editor-open.csproj

using Core.Services;

int passed = 0, failed = 0;

void Check(string name, bool ok, string detail = "")
{
    if (ok) { passed++; Console.WriteLine($"  PASS  {name}"); }
    else { failed++; Console.WriteLine($"  FAIL  {name}   {detail}"); }
}

var store = new PendingEditorOpenStore();

// ── T1 初始无 pending ─────────────────────────────────────────────────
Check("T1 初始无 pending", !store.HasPending && store.Peek() == null && store.TryConsume() == null);

// ── T2 Request → HasPending / Peek ────────────────────────────────────
store.Request(@"C:\ws\TestScripts\login.py");
Check("T2a Request 后 HasPending", store.HasPending);
Check("T2b Peek 返回登记路径", store.Peek() == @"C:\ws\TestScripts\login.py");
Check("T2c Peek 不清除", store.HasPending);

// ── T3 Request(null/空白) 撤销 ────────────────────────────────────────
store.Request(null);
Check("T3a Request(null) 撤销", !store.HasPending);
store.Request("   ");
Check("T3b Request(空白) 撤销", !store.HasPending);

// ── T4 消费者未就绪：不消费、请求保留（修复核心） ─────────────────────
store.Request(@"C:\ws\a.md");
var notReady = store.TryConsume(() => false);
Check("T4a 未就绪 TryConsume 返回 null", notReady == null, notReady ?? "<null>");
Check("T4b 未就绪时请求被保留", store.HasPending && store.Peek() == @"C:\ws\a.md");

// ── T5 就绪后恰好消费一次 ─────────────────────────────────────────────
var consumed = store.TryConsume(() => true);
Check("T5a 就绪 TryConsume 返回路径", consumed == @"C:\ws\a.md", consumed ?? "<null>");
Check("T5b 消费后清空（二次为 null）", !store.HasPending && store.TryConsume() == null);

// ── T6 Complete 仅匹配时销账 ──────────────────────────────────────────
store.Request(@"C:\ws\b.md");
store.Complete(@"C:\ws\OTHER.md");
Check("T6a Complete 不匹配 → 保留", store.Peek() == @"C:\ws\b.md");
store.Complete(@"C:\WS\B.MD"); // 大小写不敏感
Check("T6b Complete 大小写不敏感匹配 → 清除", !store.HasPending);

// ── T7 后写覆盖先写 ───────────────────────────────────────────────────
store.Request(@"C:\ws\first.md");
store.Request(@"C:\ws\second.md");
Check("T7 后写覆盖", store.Peek() == @"C:\ws\second.md");

// ── T8 Clear ─────────────────────────────────────────────────────────
store.Clear();
Check("T8 Clear 清空", !store.HasPending);

// ── T9 并发不产生重复/鬼值 ────────────────────────────────────────────
{
    var s = new PendingEditorOpenStore();
    var results = new System.Collections.Concurrent.ConcurrentBag<string?>();
    var ready = false;

    var writers = Enumerable.Range(0, 200).Select(i => $"C:\\ws\\f{i}.md").ToArray();
    Parallel.ForEach(writers, p => s.Request(p));

    // 未就绪时并发消费：必须全部返回 null 且请求仍保留
    Parallel.For(0, 50, _ => results.Add(s.TryConsume(() => ready)));
    bool noneConsumedWhileNotReady = results.All(r => r == null);
    bool stillPending = s.HasPending;

    // 就绪后并发消费：只能有一个拿到值
    ready = true;
    results.Clear();
    Parallel.For(0, 50, _ => results.Add(s.TryConsume(() => ready)));
    int got = results.Count(r => r != null);

    Check("T9 并发不重复消费", noneConsumedWhileNotReady && stillPending && got == 1,
        $"noneWhileNotReady={noneConsumedWhileNotReady} stillPending={stillPending} got={got}");
}

// ── T10 真实竞态时序（Request → 多次未就绪 → 就绪 → 恰好一次） ────────
{
    var s = new PendingEditorOpenStore();
    var target = @"C:\ws\created_by_chat.py";
    var drainCalls = 0;
    string? opened = null;

    // 工具侧提交请求（等价 create_file 的 Request）
    s.Request(target);

    // 编辑器视图首次加载：MonacoRegion 还没注册 → 连续几次兜底都拿不到，但请求不丢
    for (int i = 0; i < 5; i++)
    {
        drainCalls++;
        var p = s.TryConsume(() => false); // regionReady=false
        if (p != null) opened = p;
    }
    Check("T10a 未就绪期间未打开且请求保留", opened == null && s.HasPending && drainCalls == 5);

    // MonicaRegion 注册完成后一次兜底 → 恰好打开一次
    opened = s.TryConsume(() => true);
    Check("T10b 就绪后恰好打开一次", opened == target, opened ?? "<null>");
    Check("T10c 再次兜底不再打开", s.TryConsume(() => true) == null && !s.HasPending);
}

// ── T11 快路径销账：事件已打开后，Loaded 兜底不再重复打开 ─────────────
{
    var s = new PendingEditorOpenStore();
    s.Request(@"C:\ws\fast.md");
    // 快路径 OnOpenRawFile 内部销账
    s.Complete(@"C:\ws\fast.md");
    Check("T11 快路径销账后兜底不再打开", s.TryConsume(() => true) == null && !s.HasPending);
}

// ── T12 Monaco 的 Unicode 高亮策略：全角标点白名单，而不是一刀切关掉 ──────
//
// 现场：打开生成的测试方案/测试报告，满屏 "The character U+FF08 could be confused
// with the ASCII character U+0028"，把真正该看的提示埋掉。
// 中文正文用全角标点是规范（GB/T 15834），所以改编辑器配置，不改正文。
{
    var html = ReadRepoFile("src/TestStudio/wwwroot/index.html");

    Check("T12a 编辑器设置了 unicodeHighlight 白名单",
        html.Contains("__tsUnicodeHighlight") && html.Contains("allowedCharacters"),
        "没有白名单 ⇒ 每份中文文档满屏「易混字符」告警");

    Check("T12b 常见中文标点都在白名单里",
        new[] { "'，'", "'。'", "'：'", "'（'", "'）'", "'“'", "'”'", "'《'", "'》'", "'、'", "'；'", "'！'", "'？'" }
            .All(html.Contains),
        "只挑几个 ⇒ 换一份文档又会冒出没白名单的那几个");

    Check("T12c ambiguousCharacters 仍开着（全角数字/字母、同形字还要能报）",
        html.Contains("ambiguousCharacters: true"),
        "一刀切关掉 ⇒ JSON 步骤里混进全角数字 １２３ 再也发现不了");

    Check("T12d invisibleCharacters 仍开着（BEL/U+000B 这类才是真乱码）",
        html.Contains("invisibleCharacters: true"),
        "关掉这档 ⇒ Word 另存的 BEL(U+0007) 与 U+000B 又变回「看不出来但明明有」");

    Check("T12e 主编辑器与 Git Diff 双栏都挂上了同一份策略",
        System.Text.RegularExpressions.Regex.Matches(html, "unicodeHighlight: window\\.__tsUnicodeHighlight").Count == 2,
        "漏一处 ⇒ Git 里看含中文注释的 diff 照样满屏告警");
}

Console.WriteLine();
Console.WriteLine($"结果: {passed} PASS / {failed} FAIL");
return failed == 0 ? 0 : 1;

static string ReadRepoFile(string relativePath)
{
    // 门禁从仓库根目录跑（verify-all.sh 都是 cd 到根），找不到就往上找几层
    var dir = new DirectoryInfo(Directory.GetCurrentDirectory());
    for (int i = 0; i < 6 && dir is not null; i++, dir = dir.Parent)
    {
        var candidate = Path.Combine(dir.FullName, relativePath);
        if (File.Exists(candidate)) return File.ReadAllText(candidate);
    }
    return "";
}
