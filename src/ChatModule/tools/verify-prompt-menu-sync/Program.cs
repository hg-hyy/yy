// verify-prompt-menu-sync：提示词里的菜单清单必须与架构文档一致
//
// 背景（2026-12-06）：postrule.md 的 menuTexts 是**硬编码**的一级菜单列表，用于
// "点菜单前自动补 switch_to_main_frame"。它和 systemarch.md 各写一份，必然漂移；
// 而漂移**不报错**——只是规则不触发，回放点「运行配置」时不会切主帧，失败现场离根因很远。
//
// 这条门禁把两边钉在一起：systemarch 的菜单块（由 tools/sut-menu-scan 自动生成）
// 里的每个一级菜单，都必须出现在 postrule 的 menuTexts 里。
//
// 注意方向：**menuTexts 可以多**（例如「超级管理员」是账号下拉里的文字，不是菜单），
// 但**不能少**。少了就是漏配。

using System.Text.RegularExpressions;

var root = FindRepoRoot();
string archPath = Path.Combine(root, "src/Agent/Resources/Prompts/systemarch.md");
string postPath = Path.Combine(root, "src/Agent/Resources/Prompts/postrule.md");

int pass = 0, fail = 0;
void Check(string name, bool ok, string detail = "")
{
    Console.WriteLine($"  {(ok ? "PASS" : "FAIL")}  {name}{(detail.Length > 0 ? "  → " + detail : "")}");
    if (ok) pass++; else fail++;
}

string arch = File.ReadAllText(archPath);
string post = File.ReadAllText(postPath);

// ── 1. systemarch 里必须有自动生成的菜单块 ──
const string begin = "<!-- MENUS:BEGIN";
const string end = "<!-- MENUS:END -->";
int b = arch.IndexOf(begin, StringComparison.Ordinal);
int e = arch.IndexOf(end, StringComparison.Ordinal);
Check("M1 systemarch.md 有自动生成的菜单标记块（否则脚本无法维护）", b >= 0 && e > b);

string block = (b >= 0 && e > b) ? arch.Substring(b, e - b) : "";
var codeMatch = Regex.Match(block, @"```\s*\n(.+?)\n```", RegexOptions.Singleline);
Check("M2 菜单块里有「一级菜单」代码块", codeMatch.Success);

string[] archMenus = codeMatch.Success
    ? codeMatch.Groups[1].Value.Split('|').Select(s => s.Trim()).Where(s => s.Length > 0).ToArray()
    : [];
Check("M3 一级菜单数量合理（5~20）", archMenus.Length is >= 5 and <= 20, $"实际 {archMenus.Length} 项");

// ── 2. postrule 的 menuTexts 必须覆盖 systemarch 的全部菜单 ──
var menuMatch = Regex.Match(post, @"""menuTexts""\s*:\s*\[(.*?)\]", RegexOptions.Singleline);
Check("M4 postrule.md 里有 menuTexts 数组", menuMatch.Success);

string[] postMenus = menuMatch.Success
    ? Regex.Matches(menuMatch.Groups[1].Value, @"""([^""]+)""").Select(m => m.Groups[1].Value).ToArray()
    : [];

var missing = archMenus.Where(m => !postMenus.Contains(m)).ToArray();
Check("M5 postrule.menuTexts 覆盖 systemarch 的全部一级菜单（少一个 = 点它不切主帧）",
    missing.Length == 0, missing.Length > 0 ? "缺：" + string.Join(" / ", missing) : "");

// ── 3. 反向：postrule 里不该有 systemarch 完全没有的「菜单样」条目 ──
//   只提示不失败（「超级管理员」这类是账号下拉文字，允许存在）。
var extra = postMenus.Where(m => !archMenus.Contains(m)).ToArray();
Console.WriteLine($"  INFO  menuTexts 中不在菜单块的条目：{(extra.Length > 0 ? string.Join(" / ", extra) : "（无）")}");

Console.WriteLine();
Console.WriteLine($"===== {pass} PASS / {fail} FAIL =====");
return fail == 0 ? 0 : 1;

static string FindRepoRoot()
{
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir is not null)
    {
        if (Directory.Exists(Path.Combine(dir.FullName, "src/Agent"))) return dir.FullName;
        dir = dir.Parent;
    }
    return Directory.GetCurrentDirectory();
}
