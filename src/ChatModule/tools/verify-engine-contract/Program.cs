using System.IO;
using Core.Services;

// ─────────────────────────────────────────────────────────────────────────────
// verify-engine-contract —— 执行引擎的**版本契约**（2026-12-02）
//
// 为什么需要一套门禁：moli 的保真度结论（docs/sut-gap-report-2026-11-18.md：
// 48/51 = 94.1%）是**按 1.1.26 测出来的**。用户装的版本不同，那组数字就不适用，
// 而现象只是"用例莫名其妙失败" —— 没人会往引擎版本上想。
//
// 这条契约的失效方式全是静默的：
//   ① 探版本的代码被删 ⇒ 日志里没有版本，报告也说不清这批结论对应哪个引擎；
//   ② 版本比较写反（低于基准却判成"没问题"）⇒ 恰恰是最需要提示的那种情况不提示；
//   ③ 探不到就当旧版本 ⇒ 正常环境被误报成有问题，提示变成噪音；
//   ④ 跑批工具不打印版本 ⇒ 报告与实测引擎对不上号。
//
// ★ 判前一律 CodeOnly()：注释里写着旧措辞会误判命中。
// ─────────────────────────────────────────────────────────────────────────────

int pass = 0, fail = 0;

void Check(string name, bool ok, string? detail = null)
{
    if (ok) { pass++; Console.WriteLine($"  PASS  {name}"); }
    else { fail++; Console.WriteLine($"  FAIL  {name}{(detail is null ? "" : "  → " + detail)}"); }
}

string root = AppContext.BaseDirectory;
while (!File.Exists(Path.Combine(root, "TestStudio.slnx")) && root.Length > 3)
    root = Path.GetDirectoryName(root)!;

string Read(string rel) => File.ReadAllText(Path.Combine(root, rel));

static string CodeOnly(string text)
{
    // ★ 2026-12-12：单遍扫描，// 优先于 /* */（旧实现会把 `// 见 a/*.json` 当块注释开始，吞掉后面整段）
    var sb = new System.Text.StringBuilder(text.Length);
    for (var i = 0; i < text.Length; i++)
    {
        if (text[i] == '/' && i + 1 < text.Length)
        {
            if (text[i + 1] == '/')
            {
                while (i < text.Length && text[i] != '\n') i++;
                sb.Append('\n');
                continue;
            }
            if (text[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < text.Length && !(text[i] == '*' && text[i + 1] == '/')) i++;
                i++;
                continue;
            }
        }
        sb.Append(text[i]);
    }
    return sb.ToString();
}

var engine = CodeOnly(Read("src/Core/Services/BrowserEngineManager.cs"));
var runner = CodeOnly(Read("src/TestModule/tools/run-sut-suite/Program.cs"));

// 取一段代码（按起止标记；找不到就返回空串 ⇒ 相关断言自然红，而不是抛）
static string Slice(string text, string start, string end)
{
    int from = text.IndexOf(start, StringComparison.Ordinal);
    if (from < 0) return "";
    int to = text.IndexOf(end, from + start.Length, StringComparison.Ordinal);
    return to < 0 ? text[from..] : text[from..to];
}

var probe = Slice(engine, "public static async Task<string?> ProbeVersionAsync", "public static string? ResolveMoliPath");

Console.WriteLine("── ① 版本契约 ──────────────────────────────────────────────");

Check("V1 实测基准钉在代码里（1.1.26），且与文档同源",
    engine.Contains("TestedMoliVersion = \"1.1.26\"")
    && File.Exists(Path.Combine(root, "docs", "sut-gap-report-2026-11-18.md")),
    "基准只在文档里 ⇒ 代码不知道自己在按哪个版本测；只在代码里 ⇒ 看文档的人不知道");

Check("V2 启动时真的探版本（不是有函数没人调）",
    engine.Contains("ProbeVersionAsync(exe, ct)")
    && engine.Contains("LastMoliVersion =")
    && engine.Contains("--version"),
    "探版本函数存在但没人调 ⇒ 日志里永远没有版本，报告说不清这批结论对应哪个引擎");

Check("V3 低于基准只提示、不阻断",
    engine.Contains("versionWarning")
    && engine.Contains("保真度结论")
    && !engine.Contains("return (false, $\"moli 版本")
    // 探不到（超时/没有 --version/权限）一律当"探不到"，不能因此判失败
    && probe.Contains("catch")
    && probe.Contains("return null;"),
    "探不到版本就判失败 ⇒ 正常环境跑不起来；把警告当失败 ⇒ 用户没法排查只能绕开");

Check("V4 版本比较按三段走（不是字符串比较）",
    engine.Contains("v.Major < tested.Major")
    && engine.Contains("v.Minor < tested.Minor")
    && engine.Contains("v.Patch < tested.Patch"),
    "字符串比较下 \"1.10.0\" < \"1.9.0\"，低版本会被判成高版本");

Console.WriteLine();
Console.WriteLine("── ② 跑批报告要对得上引擎 ────────────────────────────────");

Check("V5 跑批工具打印 moli 版本（与 SUT 版本同一段指纹）",
    runner.Contains("LastMoliVersion")
    && runner.Contains("实测基准")
    && runner.Contains("BrowserEngineKind.Moli"),
    "报告里只有 SUT 版本 ⇒ 换了个引擎跑出来的数字与上一批混在一起，回归结论不可信");

Console.WriteLine();
Console.WriteLine("── ④ 外部工具路径（路径铁律）────────────────────────────────");

var cad = CodeOnly(Read("src/ElectricalModule/Services/ElectricalCadExportService.cs"));

Check("V8 工具路径三个基点齐全（含铁律那层 <程序目录>/TestStudio）",
    engine.Contains("RelativeMoliBases")
    && engine.Contains("Path.Combine(b, \"TestStudio\")")
    && engine.Contains("DefaultMoliCandidates")
    && engine.Contains("ResolveConfiguredPath")
    && File.Exists(Path.Combine(root, "Tests", "StudioTest", "MoliVersionTests.cs")),
    "数据根 2026-11-30 迁到 %USERPROFILE%\\TestStudio 后，同一个 \"TestStudio/Tools\" 指向两个目录；" +
    "旧解析只认 <程序目录> 与 数据根，恰好漏掉铁律那层 ⇒ 配置写了 Tools/moli.exe 却报找不到");

Check("V9 CAD 引擎与 moli 认同一批位置（含数据根 Tools）",
    cad.Contains("DataRoot.Resolve(), \"Tools\", \"OpenCADStudio.exe\"")
    && cad.Contains("Path.Combine(baseDir, \"TestStudio\", \"Tools\", \"OpenCADStudio.exe\")"),
    "两套工具各认一套路径 ⇒ 用户按铁律放好 OpenCADStudio 却找不到 moli（或反之），" +
    "而错误信息只会说「没找到」");

Check("V10 复用在跑的 moli 时也从 CDP 取版本",
    engine.Contains("Moli-Version")
    && engine.Contains("reused")
    && engine.Contains("LastMoliVersion"),
    "只在「我们自己拉起」那条路探版本 ⇒ 用户手动开的 moli 永远是「版本未知」，契约形同虚设");

Console.WriteLine();
Console.WriteLine("── ③ 语义单测 ────────────────────────────────────────────");

Check("V6 解析/比较的单测存在",
    File.Exists(Path.Combine(root, "Tests", "StudioTest", "MoliVersionTests.cs")),
    "纯函数没有理由不测");

// 行为侧：直接用被测程序集跑一遍（不是只读源码）
Check("V7 解析与比较的实际行为正确",
    BrowserEngineManager.ParseVersion("moli 1.1.26") == (1, 1, 26)
    && BrowserEngineManager.ParseVersion("moli.exe v1.2.0") == (1, 2, 0)
    && BrowserEngineManager.ParseVersion("1.1") == (1, 1, 0)
    && BrowserEngineManager.ParseVersion("no version") is null
    && BrowserEngineManager.IsBelowTested(BrowserEngineManager.ParseVersion("1.1.25"))
    && !BrowserEngineManager.IsBelowTested(BrowserEngineManager.ParseVersion("1.1.26"))
    && !BrowserEngineManager.IsBelowTested(null),
    "低版本必须判出来；探不到不能当成旧版本（否则正常环境被误报）");

Console.WriteLine();
Console.WriteLine($"汇总: {pass} PASS / {fail} FAIL");
return fail == 0 ? 0 : 1;
