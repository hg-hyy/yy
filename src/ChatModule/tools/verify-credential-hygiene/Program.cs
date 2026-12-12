using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Core.Models;

// ─────────────────────────────────────────────────────────────────────────────
// 凭据卫生 P0 的门禁（2026-11-18）
//
// 为什么单独一套：凭据问题的失效方式是"不报错、只泄露"——
// ① 某个模型的默认值又写成真实口令 ⇒ 新建对象即带出密码；
// ② 老配置里的旧默认值没人清 ⇒ 升级后还在用同一套口令；
// ③ 清理把用户自己填的口令一起抹了 ⇒ 用户遇到"升级后连不上"。
// 三条都不会让编译或测试变红，只能靠这里逐个钉住。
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

Console.WriteLine("── ① 新建对象不许自带口令 ──────────────────────────────────");

Check("H1 主机 / 部署 / 待测站点 / 企业微信的凭据默认值都是空",
    new HostTarget().Password.Length == 0
    && new HostTarget().PrivateKeyPassphrase.Length == 0
    && new DeployConfig().Password.Length == 0
    && new DeployConfig().DbPassword.Length == 0
    && new UserConfig().Password.Length == 0
    && new WeChatConfig().WeComSecret.Length == 0
    && new WeChatConfig().WeComAccessToken.Length == 0
    && new WeChatConfig().CallbackToken.Length == 0
    && new WeChatConfig().CallbackEncodingAesKey.Length == 0,
    "旧默认值都是真实口令：新建对象的瞬间就把别人的密码填进了弹窗");

Console.WriteLine();
Console.WriteLine("── ② 源码里不许再有「凭据名 = 非空字面量」──────────────────");

// 只查"凭据语义"的成员名；TokenPath / TokenUrl 这类不是凭据，不能误伤
const string secretNames = "Password|Passwd|Pwd|DbPassword|WeComSecret|ApiKey|ApiSecret|AccessToken|CallbackToken|EncodingAesKey|PrivateKeyPassphrase";
var secretAssignment = new Regex(@"(?<![\w.])(" + secretNames + @")\s*=\s*""([^""]{4,})""", RegexOptions.Compiled);

// ★ 跳过本门禁自己：它的判断规则里就写着这些名字，扫自己必然命中
var gateDir = Path.Combine(root, "src", "ChatModule", "tools", "verify-credential-hygiene");
var offenders = Directory.GetFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
    .Where(f => !f.StartsWith(gateDir, StringComparison.OrdinalIgnoreCase))
    .SelectMany(f =>
    {
        // ★ 2026-12-12：同一份文本既喂正则又切行 —— 分两次读在 CRLF 下偏移会差，
        var text = File.ReadAllText(f);
        var lines = text.Split('\n');
        return secretAssignment.Matches(text)
            // ★ 显式豁免：harness 里的明显假值（"sk-test" / "secret"）允许带 `gate-ok: fake-credential` 标注。
            //   用标注而不是路径白名单：白名单覆盖整个文件，而漏进来的真实口令往往就在同一个文件里。
            .Where(m => !LineOf(lines, m.Index).Contains("gate-ok: fake-credential"))
            .Select(m => Path.GetFileName(f) + ": " + m.Groups[1].Value);
    })
    .Distinct()
    .ToList();

Check("H2 src 下没有凭据成员被赋非空字面量", offenders.Count == 0, string.Join("; ", offenders.Take(6)));

Check("H3 指纹表只存指纹（该文件里的字面量要么为空、要么是 16 位十六进制）",
    QuotedLiterals("src/Core/Models/LegacyCredentialDefaults.cs")
        .All(v => v.Length == 0 || (v.Length == 16 && v.All(Uri.IsHexDigit))),
    "清理凭据的代码自己变成凭据泄露源是最糟的一种蠢");

Console.WriteLine();
Console.WriteLine("── ③ 老配置能被清理，且只清旧的 ────────────────────────────");

var config = new ConfigModel();
config.HostTargets.Add(new HostTarget { Password = "OLD", PrivateKeyPassphrase = "MINE" });
config.DeployConfig.DbPassword = "OLD";

int cleared = LegacyCredentialDefaults.Scrub(config, v => v == "OLD");

Check("H4 只清命中的字段，用户自己填的一律不动",
    cleared == 2 && config.HostTargets[0].Password.Length == 0
    && config.HostTargets[0].PrivateKeyPassphrase == "MINE"
    && config.DeployConfig.DbPassword.Length == 0);

Check("H5 清理幂等（第二次 0 处 ⇒ 不会反复写盘）",
    LegacyCredentialDefaults.Scrub(config, v => v == "OLD") == 0);

Check("H6 判定可以注入（测试与门禁能在不写明文的前提下验证）",
    Read("src/Core/Models/LegacyCredentialDefaults.cs").Contains("Func<string?, bool>? isLegacy"));

Check("H7 名单非空且按指纹查询", LegacyCredentialDefaults.KnownCount >= 8
    && !LegacyCredentialDefaults.IsLegacyHash("0000000000000000"));

Console.WriteLine();
Console.WriteLine("── ④ 接线：加载时清、清完落盘 ──────────────────────────────");

var storage = Read("src/Tools/Services/StorageService.cs");

Check("H8 配置加载时调用清理，并在命中时落盘",
    storage.Contains("LegacyCredentialDefaults.Scrub(ConfigModel)")
    && storage.Contains("SaveAppConfig(\"清除历史默认口令\")"),
    "只清理不落盘 ⇒ 每次启动都清一遍内存，磁盘上仍是旧口令");

Console.WriteLine();
Console.WriteLine("── ⑤ 凭据不许出现在工具输出与日志里 ────────────────────────");

var remote = Read("src/Agent/Tools/RemoteHostTools.cs");

Check("H9 主机工具的输出只用 user@ip，不含口令", !remote.Contains("target.Password") && remote.Contains("target.User}@{target.Ip"));

Check("H10 脱敏器覆盖口令形态",
    Read("src/Agent/Middlewares/PiiRedactor.cs").Contains("passwd")
    && Read("src/Agent/Middlewares/PiiRedactor.cs").Contains("pwd"));

Console.WriteLine();
Console.WriteLine("── ⑥ 结论必须落在文档里（含「需要轮换」）────────────────────");

var docs = Read("docs/agent-audit-framework-2026-11-17.md");

Check("H11 文档记录了「旧值必须轮换」与本次清理口径",
    docs.Contains("必须轮换") && (docs.Contains("凭据卫生") || docs.Contains("§6.14")));

Check("H12 语义单测存在", File.Exists(Path.Combine(root, "Tests", "StudioTest", "CredentialHygieneTests.cs")));

Console.WriteLine();
Console.WriteLine($"汇总: {pass} PASS / {fail} FAIL");
return fail == 0 ? 0 : 1;

// 取某个 .cs 文件里的字符串字面量（只取 `= "..."` 右值形态，避免注释里的引号误判）
string LineOf(string[] lines, int offset)
{
    int acc = 0;
    foreach (var line in lines)
    {
        acc += line.Length + 1;   // 按换行切分、行内保留换行符 ⇒ LF 与 CRLF 都精确
        if (offset < acc) return line;
    }
    return "";
}

List<string> QuotedLiterals(string relative)
{
    var text = File.ReadAllText(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
    return Regex.Matches(text, "=\\s*\"([^\"]*)\"")
        .Select(m => m.Groups[1].Value)
        .ToList();
}
