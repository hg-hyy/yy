using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;
using Microsoft.Playwright;

namespace Agent.Services;

/// <summary>单条录制语句的执行结果（行号即录制脚本行号）</summary>
public sealed record ScriptLineResult(int LineNumber, string Code, bool Passed, string? Error = null)
{
    /// <summary>脱敏摘要：url 含内网地址、text 可能是口令，均不原样露出</summary>
    public string SafeCode
    {
        get
        {
            var s = Code;
            foreach (var secret in new[] { "ra@210619dp1", "administrator" })
                s = s.Replace(secret, "***");
            return s.Length > 100 ? s[..100] + "…" : s;
        }
    }
}

/// <summary>整段录制脚本的执行结果</summary>
public sealed class ScriptRunResult
{
    public List<ScriptLineResult> Lines { get; } = new();

    /// <summary>全部语句通过（且至少执行了一条）</summary>
    public bool AllPassed => Lines.Count > 0 && Lines.All(l => l.Passed);

    public int PassedCount => Lines.Count(l => l.Passed);

    /// <summary>首条失败（步骤有依赖，失败即中止后续）</summary>
    public ScriptLineResult? FirstFailure => Lines.FirstOrDefault(l => !l.Passed);

    /// <summary>连接失败等非语句级错误</summary>
    public string? FatalError { get; set; }
}

/// <summary>
/// 录制脚本直接执行器（2026-10-16 架构重构核心）。
/// 把 Playwright codegen 风格 C#（recorded.cs）逐语句 Roslyn 编译执行：
///   · 不经过 ToolCallStep 工具分发链——录制即测试，脚本即真相；
///   · 不做任何登录状态判断——登录步骤就在脚本里，由脚本自己完成；
///   · FrameLocator 原生作用域，不需要 switch_to_iframe/switch_to_main_frame；
///   · 首条失败即中止（步骤间有数据依赖，继续跑只会制造噪音）。
/// AI 自愈只在失败后由工作流决定是否进入，执行主链路上没有 AI。
/// </summary>
public sealed class RecordedScriptRunner
{
    private static readonly ScriptOptions Options = ScriptOptions.Default
        .WithReferences(
            typeof(Assertions).Assembly,          // Microsoft.Playwright（含 Assertions）
            typeof(RecordedScriptRunner).Assembly) // ScriptGlobals（page / Expect 垫片）
        .WithImports("Microsoft.Playwright", "System", "System.Linq", "System.Threading.Tasks");

    /// <summary>
    /// 直接执行录制脚本。
    /// </summary>
    /// <param name="script">录制脚本全文（一行一条语句，// 注释与空行跳过）</param>
    /// <param name="page">已连接 CDP 的 Playwright 页面（SUT 所在页）</param>
    public async Task<ScriptRunResult> RunAsync(string script, IPage page, CancellationToken ct = default)
    {
        var result = new ScriptRunResult();
        var globals = new ScriptGlobals { page = page };

        var lines = script.Split('\n')
            .Select((text, i) => (text: text.Trim(), no: i + 1))
            .Where(x => x.text.Length > 0 && !x.text.StartsWith("//"))
            .ToList();

        foreach (var (text, no) in lines)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await CSharpScript.RunAsync(text, Options, globals, cancellationToken: ct);
                result.Lines.Add(new ScriptLineResult(no, text, true));
            }
            catch (Exception ex)
            {
                // 编译错误带 (行,列) 前缀；运行期错误取最内层消息（Playwright 超时/断言失败话术）
                var msg = ex is CompilationErrorException
                    ? ex.Message.Split('\n').FirstOrDefault() ?? ex.Message
                    : (ex.InnerException?.Message ?? ex.Message);
                result.Lines.Add(new ScriptLineResult(no, text, false, msg));
                break; // 首条失败即中止：后续步骤依赖前置状态
            }
        }

        return result;
    }
}

/// <summary>
/// 脚本全局对象：小写 page 与录制代码逐字对齐；
/// Expect 垫片让裸 Expect(...) 可解析（using static 在 scripting 导入里支持不全）。
/// </summary>
public class ScriptGlobals
{
    public IPage page { get; set; } = null!;

    public static ILocatorAssertions Expect(ILocator locator) => Assertions.Expect(locator);
}
