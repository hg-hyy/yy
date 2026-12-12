using Agent.Services;
using Microsoft.Playwright;

// ════════════════════════════════════════════════════════════════
// replay-live — 录制脚本对活体 SUT 的直接执行验证（无 AI、无工具分发、无登录判断）
// 用法: dotnet run --project src/TestModule/tools/replay-live -- [--file <脚本路径>] [--clear-cookies]
//   --file          默认 tools/e2e/recorded.cs
//   --clear-cookies 先清 cookie 再跑（冷启动登录场景；默认不清，最小侵入）
// 退出码: 0=全通  1=有失败  2=环境/参数错误
// ════════════════════════════════════════════════════════════════

string? file = null;
bool clearCookies = false;
for (int i = 0; i < args.Length; i++)
{
    if (args[i] == "--file" && i + 1 < args.Length) file = args[++i];
    else if (args[i] == "--clear-cookies") clearCookies = true;
}

file ??= Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "e2e", "recorded.cs");
file = Path.GetFullPath(file);
if (!File.Exists(file))
{
    Console.WriteLine($"脚本不存在: {file}");
    return 2;
}

Console.WriteLine($"脚本: {file}");
var script = await File.ReadAllTextAsync(file);
var stmtCount = script.Split('\n').Count(l => l.Trim().Length > 0 && !l.TrimStart().StartsWith("//"));
Console.WriteLine($"语句数: {stmtCount}");

using var playwright = await Playwright.CreateAsync();
var browser = await playwright.Chromium.ConnectOverCDPAsync("http://127.0.0.1:9222");
var page = browser.Contexts.SelectMany(c => c.Pages)
    .FirstOrDefault(p => !p.Url.StartsWith("extension://") && !p.Url.Contains("background"))
    ?? await browser.Contexts[0].NewPageAsync();
Console.WriteLine($"SUT 页面: {page.Url[..Math.Min(80, page.Url.Length)]}");

if (clearCookies)
{
    // SUT 是 SPA：会话令牌在 localStorage/sessionStorage，光清 cookie 退不出登录
    // （与 record-daily.mjs 录制时的冷启动动作逐字对齐）
    await page.EvaluateAsync("localStorage.clear(); sessionStorage.clear();");
    await browser.Contexts[0].ClearCookiesAsync();
    Console.WriteLine("已清 cookie + localStorage + sessionStorage（冷启动）");
}

var runner = new RecordedScriptRunner();
var result = await runner.RunAsync(script, page);

foreach (var line in result.Lines)
{
    Console.WriteLine(line.Passed
        ? $"  [PASS] L{line.LineNumber}  {line.SafeCode}"
        : $"  [FAIL] L{line.LineNumber}  {line.SafeCode}\n         ↳ {line.Error}");
}

Console.WriteLine($"\n汇总: {result.PassedCount}/{result.Lines.Count} 通过" +
                  (result.FirstFailure is { } f ? $"，首败于 L{f.LineNumber}" : "，全部通过"));
return result.AllPassed ? 0 : 1;
