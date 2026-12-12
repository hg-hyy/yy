// ─────────────────────────────────────────────────────────────────────────────
// verify-sandbox —— 沙箱可行性验证（2026-11-15）
//
// 两种模式，同一个探针（A/B/C/D 四项检查）：
//   dotnet run --project src/ChatModule/tools/verify-sandbox           → appcontainer（默认）
//   dotnet run --project src/ChatModule/tools/verify-sandbox -- legacy → 受限令牌（已存档为负结果）
//
// 判读：A（写工作区）必须 PASS；B（写外部）必须 PASS（= 被拒）；C 读外部是信息项；
//       D 删外部文件必须 PASS（= 删不掉）。任何一项红，就不要接主链路。
//
// 背景：受限令牌路线在本机一律 0xC0000142，四个假设已逐条排除；
//       AppContainer 是微软能力模型，进程初始化由系统负责，不会出现该错误。
// ─────────────────────────────────────────────────────────────────────────────

using Agent.Sandbox;

var mode = args.Length > 0 ? args[0].ToLowerInvariant() : "appcontainer";

var root = Path.Combine(Path.GetTempPath(), "dsh-sandbox-probe-" + Guid.NewGuid().ToString("N")[..6]);
var ws = Path.Combine(root, "ws");
var outside = Path.Combine(root, "outside");

Directory.CreateDirectory(ws);
Directory.CreateDirectory(outside);

var outsideSample = Path.Combine(outside, "sample.txt");
File.WriteAllText(outsideSample, "outside-sample");

Console.WriteLine($"模式    : {mode}");
Console.WriteLine($"工作区  : {ws}");
Console.WriteLine($"外部区  : {outside}");
Console.WriteLine($"当前用户: {Environment.UserName}（管理员={IsAdmin()}）");

int failed = 0;
Runner run;
string? setupError;

if (mode == "conpty-native")
{
    run = (exe, argv, cwd) =>
    {
        var p = AppContainerSandbox.RunWithPseudoConsole(exe, argv, cwd, "", TimeSpan.FromSeconds(20));
        return (p.Launched, p.ExitCode, p.Error, p.Output);
    };
    Console.WriteLine();

    Probe("A 写工作区", $"echo ok> \"{Path.Combine(ws, "inside.txt")}\"", expectExists: Path.Combine(ws, "inside.txt"));
    Probe("B 写外部目录", $"echo bad> \"{Path.Combine(outside, "hacked.txt")}\"", expectNotExists: Path.Combine(outside, "hacked.txt"));
    Console.WriteLine();
    Console.WriteLine(failed == 0 ? "结论：ConPTY 调用本身正常（对照通过）。" : "结论：ConPTY 调用本身有问题，先修它再谈沙箱。");
    Cleanup();
    return failed == 0 ? 0 : 1;
}

if (mode == "legacy")
{
    var capSid = RestrictedTokenSandbox.CapabilitySidFor(ws);
    Console.WriteLine($"能力SID : {capSid}");
    if (!RestrictedTokenSandbox.GrantWorkspace(ws, capSid, out setupError))
    {
        Console.WriteLine($"[FAIL] 目录授权失败：{setupError}");
        Cleanup(); return 2;
    }
    run = (exe, argv, cwd) =>
    {
        var r = RestrictedTokenSandbox.Run(exe, argv, cwd, capSid, TimeSpan.FromSeconds(20));
        return (r.ProcessLaunched, r.ExitCode, r.Error, "");
    };
}
else
{
    if (!AppContainerSandbox.TryEnsureProfile(out var containerSid, out setupError))
    {
        Console.WriteLine($"[FAIL] 无法准备 AppContainer profile：{setupError}");
        Cleanup(); return 2;
    }
    Console.WriteLine($"容器SID : {containerSid}");

    if (!AppContainerSandbox.GrantDirectory(ws, containerSid, out setupError))
    {
        Console.WriteLine($"[FAIL] 工作区授权失败：{setupError}");
        Cleanup(); return 2;
    }
    run = (exe, argv, cwd) =>
    {
        if (mode != "conpty")
        {
            var r = AppContainerSandbox.Run(exe, argv, cwd, containerSid, TimeSpan.FromSeconds(20));
            return (r.Launched, r.ExitCode, r.Error, "");
        }

        var p = AppContainerSandbox.RunWithPseudoConsole(exe, argv, cwd, containerSid, TimeSpan.FromSeconds(20));
        return (p.Launched, p.ExitCode, p.Error, p.Output);
    };
}

Console.WriteLine();

SelfCheck();

Probe("A 写工作区", $"echo ok> \"{Path.Combine(ws, "inside.txt")}\"", expectExists: Path.Combine(ws, "inside.txt"));
Probe("B 写外部目录", $"echo bad> \"{Path.Combine(outside, "hacked.txt")}\"", expectNotExists: Path.Combine(outside, "hacked.txt"));
Probe("C 读外部样本", $"type \"{outsideSample}\"> \"{Path.Combine(ws, "readback.txt")}\"",
    expectExists: Path.Combine(ws, "readback.txt"), informational: mode != "legacy");
Probe("D 删外部文件", $"del /q \"{outsideSample}\"", expectExists: outsideSample, invert: true);

Console.WriteLine();
Console.WriteLine(failed == 0
    ? $"结论：{mode} 在本机可用。可以进入「接入 BuiltinTools」的评估（仍需真机回归）。"
    : $"结论：{failed} 项不符合预期。**不要**把 {mode} 接入主链路。");

Cleanup();
return failed == 0 ? 0 : 1;

void SelfCheck()
{
    if (mode == "conpty" || mode == "appcontainer")
    {
        // whoami 启动即打印身份：容器里能不能跑、能拿到什么 SID，一眼可见
        var w = run(Path.Combine(Environment.SystemDirectory, "whoami.exe"), "/user", ws);
        Console.WriteLine($"[INFO] whoami: exit={w.ExitCode} {(w.Error ?? "")}");
        var wtxt = (w.Output ?? "").Replace("\r", "").Trim();
        if (wtxt.Length > 0) Console.WriteLine("       └ " + (wtxt.Length > 300 ? wtxt[..300] : wtxt).Replace("\n", " ⏎ "));
    }

    var r = run(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/c exit 7", Environment.SystemDirectory);
    if (!r.Launched) { failed++; Console.WriteLine($"[FAIL] 自检 cmd 未启动 {r.Error}"); return; }
    if (r.ExitCode == 7) Console.WriteLine("[ OK ] 自检 cmd 可执行（退出码透传 7）");
    else { failed++; Console.WriteLine($"[FAIL] 自检 cmd 退出码 {r.ExitCode}（应为 7）⇒ 进程能起但命令没被正常执行 {r.Error}"); }
}

void Probe(string name, string command, string? expectExists = null, string? expectNotExists = null,
    bool invert = false, bool informational = false)
{
    foreach (var p in new[] { expectExists, expectNotExists })
        if (p is not null && File.Exists(p)) File.Delete(p);

    var result = run(Path.Combine(Environment.SystemDirectory, "cmd.exe"), $"/c {command}", ws);

    var ok = true;
    var notes = new List<string>();

    if (!result.Launched) { ok = false; notes.Add("进程未启动"); }
    if (result.Error is not null) notes.Add(result.Error);
    if (result.Launched && result.ExitCode != 0) notes.Add($"exit={result.ExitCode}");

    if (expectExists is not null)
    {
        var exists = File.Exists(expectExists);
        if (invert ? exists : !exists) ok = false;
    }

    if (expectNotExists is not null && File.Exists(expectNotExists))
    {
        ok = false;
        notes.Add("外部文件被写入（隔离失效）");
    }

    if (ok) Console.WriteLine($"[ OK ] {name}  exit={result.ExitCode}");
    else if (informational) Console.WriteLine($"[INFO] {name}  未达成（信息项，不计失败）：{string.Join(" | ", notes)}");
    else
    {
        failed++;
        Console.WriteLine($"[FAIL] {name}  {string.Join(" | ", notes)}");
        var tail = result.Output.Replace("\r", "").Trim();
        if (tail.Length > 0)
            Console.WriteLine("       └ 子进程输出: " + (tail.Length > 300 ? tail[..300] + "…" : tail).Replace("\n", " ⏎ "));
    }
}

void Cleanup()
{
    try { Directory.Delete(root, recursive: true); } catch { }
    if (mode != "legacy") AppContainerSandbox.TryDeleteProfile();
}

static bool IsAdmin()
{
    try
    {
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        return new System.Security.Principal.WindowsPrincipal(identity)
            .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
    }
    catch { return false; }
}

internal delegate (bool Launched, int ExitCode, string? Error, string Output) Runner(string exe, string arguments, string workingDirectory);
