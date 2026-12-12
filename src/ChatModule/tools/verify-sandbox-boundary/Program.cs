using System.IO;
using System.Linq;
using Agent.Sandbox;

// ─────────────────────────────────────────────────────────────────────────────
// 审计阶段三第 7 条的门禁：沙箱边界（2026-11-18）
//
// 这一条的结论是「明确降级为审批边界」而不是「接一个假沙箱」。所以门禁要钉的不是
// "有没有沙箱"，而是**措辞与事实一致 + 不会有人误以为有隔离 + 环境里没有凭据**：
// ① 工具描述与返回文本必须写明"不是操作系统沙箱"（模型与读日志的人都靠这两处）；
// ② 白名单机制必须真的生效，且白名单自己不含凭据键；
// ③ 主链不许引用那两个试验件（它们是负结果存档，接上去就是"看起来有保护"）。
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

var builtin = Read("src/Agent/Tools/BuiltinTools.cs");
var gateSrc = Read("src/ChatModule/tools/verify-sandbox-boundary/Program.cs");
var docs = Read("docs/agent-audit-framework-2026-11-17.md");

Console.WriteLine("── ① 措辞必须与能力一致（不许暗示有隔离）──────────────────");

int descAt = builtin.IndexOf("RunPythonSandbox(", StringComparison.Ordinal);
var descSlice = descAt > 200 ? builtin[(descAt - 900)..descAt] : "";

Check("S1 工具描述写明「不是操作系统沙箱」",
    descSlice.Contains("不是操作系统沙箱") || descSlice.Contains("不是**操作系统沙箱**"),
    "只写「隔离沙箱目录」⇒ 模型以为代码被关起来了，于是敢往里塞任意脚本");

Check("S2 描述里给出真隔离的替代路径（远程执行 / 容器）",
    descSlice.Contains("RemoteHostExec") && (descSlice.Contains("容器")));

Check("S3 每次运行的返回文本都带边界行（模型读的是返回，不是描述）",
    builtin.Contains("无文件系统/网络隔离"),
    "边界只写在工具描述里 ⇒ 读日志的人永远看不到");

Check("S4 环境构造走白名单组件，不再内联 key 列表",
    builtin.Contains("Sandbox.ChildEnvironment.Build(dir)")
    && !builtin.Contains("\"PROCESSOR_ARCHITECTURE\", \"LANG\""),
    "内联列表意味着每加一个工具就要抄一遍（抄漏就是凭据泄漏）");

Console.WriteLine();
Console.WriteLine("── ② 白名单真的挡住凭据 ────────────────────────────────────");

var probe = ChildEnvironment.Build(Path.Combine(Path.GetTempPath(), "vts-probe"));

Check("S5 白名单里没有凭据类键",
    ChildEnvironment.AllowedKeys.All(k => !ChildEnvironment.LooksLikeSecretKey(k)),
    string.Join(",", ChildEnvironment.AllowedKeys.Where(ChildEnvironment.LooksLikeSecretKey)));

Check("S6 TEMP/HOME 指向沙箱（默认凭据路径不可达）",
    probe["TEMP"]!.EndsWith("vts-probe", StringComparison.Ordinal)
    && probe["HOME"]!.EndsWith("vts-probe", StringComparison.Ordinal));

Check("S7 解释器必需的变量仍在（别把白名单收成空表）",
    probe.ContainsKey("PATH") && probe["PYTHONNOUSERSITE"] == "1");

Environment.SetEnvironmentVariable("VTS_FAKE_SECRET_TOKEN", "sk-leak");
var leaked = ChildEnvironment.Build(Path.GetTempPath()).ContainsKey("VTS_FAKE_SECRET_TOKEN");
Environment.SetEnvironmentVariable("VTS_FAKE_SECRET_TOKEN", null);

Check("S8 父进程凭据不会漏进子进程", !leaked);

Console.WriteLine();
Console.WriteLine("── ③ 试验件不许被悄悄接回主链 ──────────────────────────────");

var mainPathFiles = Directory.GetFiles(Path.Combine(root, "src", "Agent"), "*.cs", SearchOption.AllDirectories)
    .Where(f => !f.Contains(Path.Combine("Agent", "Sandbox"), StringComparison.OrdinalIgnoreCase))
    .ToList();

var wired = mainPathFiles
    .Where(f => File.ReadAllText(f).Contains("RestrictedTokenSandbox", StringComparison.Ordinal)
             || File.ReadAllText(f).Contains("AppContainerSandbox", StringComparison.Ordinal))
    .Select(f => Path.GetFileName(f))
    .ToList();

Check("S9 主链（Sandbox 目录之外）不引用两个试验件",
    wired.Count == 0,
    string.Join(",", wired) + " —— 它们是负结果存档，接上去就等于「看起来有保护」");

var restricted = Read("src/Agent/Sandbox/RestrictedTokenSandbox.cs");
Check("S10 试验件自己写明「不要接入产品」与失败码 0xC0000142",
    restricted.Contains("0xC0000142") && restricted.Contains("不要接入产品"),
    "后人看到 727 行像模像样的代码，只有这行注释能拦住他");

Console.WriteLine();
Console.WriteLine("── ④ 文档里有那句结论 ──────────────────────────────────────");

Check("S11 审计文档记录了「审批边界，不是沙箱边界」的结论与探针证据",
    docs.Contains("不是沙箱边界") || docs.Contains("不是操作系统沙箱"),
    "决策必须落在文档里：否则下一个人会重新试一遍 AppContainer");

Check("S12 本门禁自身不联网、不起进程",
    !gateSrc.Contains("System.Net." + "Http") && !gateSrc.Contains("Process" + "Start"));

Check("S13 语义单测存在", File.Exists(Path.Combine(root, "Tests", "StudioTest", "ChildEnvironmentTests.cs")));

Console.WriteLine();
Console.WriteLine("── ⑤ 真跑一次：白名单不能把 python 弄坏 ──────────────────");

// 有 python 就真跑（这是唯一能证明"白名单没把解释器搞坏"的办法）；没有就明说跳过，
// 不把"机器没装 python"记成失败。
var pythonOnPath = (Environment.GetEnvironmentVariable("PATH") ?? "")
    .Split(';', StringSplitOptions.RemoveEmptyEntries)
    .Any(dir => File.Exists(Path.Combine(dir.Trim(), "python.exe")) || File.Exists(Path.Combine(dir.Trim(), "python3.exe")));

if (!pythonOnPath)
{
    Console.WriteLine("SKIP S14 本机 PATH 上没有 python.exe（不是失败）");
}
else
{
    var smoke = await Agent.Tools.BuiltinTools.RunPythonSandbox("print('sandbox-ok')", timeoutSeconds: 30);
    Check("S14 python 在净化后的环境里仍能运行，且返回文本带边界行",
        smoke.Contains("sandbox-ok") && smoke.Contains("无文件系统/网络隔离"),
        smoke.Length > 400 ? smoke[..400] : smoke);
}

Console.WriteLine();
Console.WriteLine("── ⑥ CI 外层作业对象的降级路径（2026-12-03）──────────────────");

// ★ S15：Jenkins 的 bat 已在作业对象里，Windows 不允许嵌套 Job ⇒ AssignProcessToJobObject
//   Win32 5。旧版 fail-closed 直接抛异常 ⇒ 每次构建 S14 红，CI 失去意义。
//   修法必须在源码里"先 IsProcessInJob 确认真在 Job 中，再降级为 warning 而非抛异常"。
//   钉住源码形状，防止有人为了"严格"把降级删掉、CI 又红回去。
string jobSandboxSrc = Read("src/Agent/Sandbox/JobObjectSandbox.cs");
Check("S15 外层 Job 导致的 Win32 5 降级为 warning（CI 不误伤）",
    jobSandboxSrc.Contains("err == 5 && IsProcessInJob")
    && jobSandboxSrc.Contains("IsProcessInJob(processHandle, IntPtr.Zero, out var inJob)")
    && jobSandboxSrc.Contains("继承其进程树终止语义"),
    "删掉降级 ⇒ Jenkins 下每次构建 S14 红（Win32 5），CI 完全无意义；"
    + "只吞错误不检测 IsProcessInJob ⇒ 真权限错误被掩盖");

Console.WriteLine();
Console.WriteLine($"汇总: {pass} PASS / {fail} FAIL");
return fail == 0 ? 0 : 1;
