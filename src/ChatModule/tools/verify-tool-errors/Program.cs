using System.IO;
using System.Linq;
using Core.Models;
using Agent.Middlewares;

// ─────────────────────────────────────────────────────────────────────────────
// 审计 P1-1 的门禁：结构化错误（2026-11-18）
//
// 为什么单独一套：错误码缺失**不会报错**，只会让「整轮致命」看起来像「某一页出错」，
// 让统计漏掉一整类失败，让连续失败永远喂不到熔断器。11-17 的性能巡检事故就是这个形态。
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

var errorSrc = Read("src/Core/Models/ToolError.cs");
var mwSrc = Read("src/Agent/Middlewares/AgentMiddlewares.cs");
var cacheSrc = Read("src/Agent/Middlewares/ReadOnlyCallCache.cs");
var logSrc = Read("src/Agent/Middlewares/ToolErrorLog.cs");
var perfSrc = Read("src/Agent/Services/PerfTestService.cs");

Console.WriteLine("── ① 码表：致命与被拒必须是独立 Code ────────────────────────");

Check("F1 ToolErrorCode 里有 Fatal 与 Denied 两个独立码",
    errorSrc.Contains("Fatal,") && errorSrc.Contains("Denied,"),
    "并进 UpstreamBroken ⇒ 处置指令变成「换个方式再试」，而真正该做的是停下整轮");

Check("F2 Fatal 不可重试、也不参与熔断",
    errorSrc.Contains("public bool IsFatal => Code == ToolErrorCode.Fatal;")
    && !System.Text.RegularExpressions.Regex.IsMatch(errorSrc, @"Retryable\s*=>[^;]*Fatal"),
    "整轮已停还去重试 = 把同一个失败重放一遍");

Check("F3 致命判定走 Core 里的接口（依赖方向 Core 不认 Agent）",
    errorSrc.Contains("public interface IFatalToolError")
    && errorSrc.Contains("if (ex is IFatalToolError fatal)"),
    "让 Core 直接认 PerfRunAbortedException ⇒ Core 反向依赖 Agent（依赖方向反了）");

Check("F4 性能巡检的中止异常实现了该接口",
    perfSrc.Contains("PerfRunAbortedException")
    && perfSrc.Contains("IFatalToolError")
    && perfSrc.Contains("FatalReason => Message"));

// 顺序：致命必须在「超时/网络」之前判，否则「中止 + 超时」会被判成超时
int fatalAt = errorSrc.IndexOf("if (ex is IFatalToolError fatal)", StringComparison.Ordinal);
int timeoutAt = errorSrc.IndexOf("if (ex is TimeoutException)", StringComparison.Ordinal);
Check("F5 异常分类里致命判在超时之前",
    fatalAt > 0 && timeoutAt > fatalAt,
    "顺序反了 ⇒ 一条「进程退出（timeout 收尾）」会被归成 Timeout，然后被自动重试");

Console.WriteLine();
Console.WriteLine("── ② 文本失败也要有码（异常之外的另一半）────────────────────");

var fatalText = ToolError.FromText("错误：本轮已中止，第 12 页超时后浏览器进程退出");
var deniedText = ToolError.FromText("错误：用户没有批准这次执行。");
var timeoutText = ToolError.FromText("错误：请求超时（timeout after 30s）");
var notFoundText = ToolError.FromText("错误：找不到文件 C:/out/a.txt");
var plainText = ToolError.FromText("错误：上游返回了非预期内容");

Check("F6 文本失败能被归类（致命优先于超时）",
    fatalText.Code == ToolErrorCode.Fatal && timeoutText.Code == ToolErrorCode.Timeout
    && notFoundText.Code == ToolErrorCode.NotFound && plainText.Code == ToolErrorCode.UpstreamBroken,
    $"fatal={fatalText.Code} timeout={timeoutText.Code} notfound={notFoundText.Code}");

Check("F7 被拒是 Denied，不是故障（不该重试、不该计入熔断）",
    deniedText.Code == ToolErrorCode.Denied && !deniedText.Retryable && !deniedText.CountsTowardsBreaker);

Check("F8 失败文本判定只有一个出处（中间件与缓存都转调）",
    errorSrc.Contains("public static bool IsFailureText")
    && mwSrc.Contains("ToolError.IsFailureText(text)")
    && cacheSrc.Contains("Core.Models.ToolError.IsFailureText(result)")
    && !cacheSrc.Contains("s.StartsWith(\"错误\""),
    "三处各写一套前缀判断 ⇒ 口径一漂就有人把失败算成成功");

Check("F9 失败文本判定不误伤正常输出",
    ToolError.IsFailureText("找到了 3 个文件") == false
    && ToolError.IsFailureText("") == false
    && ToolError.IsFailureText("错误：x") && ToolError.IsFailureText("[tool-error] code=BadInput"));

Console.WriteLine();
Console.WriteLine("── ③ 接线：文本失败必须真的走到分类与记账 ──────────────────");

// 2026-12-02：会话 id 的取法改成「作用域优先」（AccountingSessionId()），记账口径随之变更。
// 这里钉的是"分类 → 记账 → 喂熔断"三件都在，不是钉某一个变量名。
Check("F10 中间件对文本失败做分类 + 记账 + 喂熔断器",
    mwSrc.Contains("ToolError.FromText(outcomeText, functionName)")
    && mwSrc.Contains("ToolErrorLog.Record(AccountingSessionId(), functionName, textError)")
    && mwSrc.Contains("if (textError.CountsTowardsBreaker) ToolFailureBreaker.Fail(functionName)"),
    "只分类不记账 ⇒ 统计还是漏；不喂熔断 ⇒ 连打五次坏命令也不拦");

Check("F11 文本失败时不再把工具算成「成功」（Success 必须在判定之后）",
    mwSrc.Contains("if (!outcomeFailed && !outcomeDenied)")
    && mwSrc.Contains("ToolFailureBreaker.Success(functionName);"),
    "无条件 Success ⇒ 失败被清零，熔断永远触发不了");

Check("F12 异常与文本失败进同一本账",
    System.Text.RegularExpressions.Regex.Matches(mwSrc, "ToolErrorLog\\.Record\\(").Count >= 2);

Check("F13 账是追加写 + 刷盘（崩溃后仍能统计）",
    logSrc.Contains("FileMode.Append") && logSrc.Contains("Flush(flushToDisk: true)"),
    "读改写整份文件 ⇒ 半截 JSON 就是静默清空");

Check("F14 记账失败绝不影响工具调用",
    logSrc.Contains("catch") && logSrc.Contains("return false;"));

Console.WriteLine();
Console.WriteLine("── ④ 回给模型的文案 ────────────────────────────────────────");

Check("F15 文案带机器可读 code 与 retryable",
    fatalText.ToAgentText("RunPerformanceTest").Contains("code=Fatal")
    && fatalText.ToAgentText("RunPerformanceTest").Contains("retryable=no"));

Check("F16 致命文案必须说清「停在哪 + 未测部分」",
    fatalText.EffectiveHint.Contains("不要逐条重试")
    && fatalText.EffectiveHint.Contains("未测"),
    "只说「失败了」 ⇒ 模型会挑几页重跑，或者把中断说成「全部通过」");

Console.WriteLine();
Console.WriteLine("── ⑤ 真账本往返 ────────────────────────────────────────────");

var session = "gate_" + Guid.NewGuid().ToString("N")[..8];
ToolErrorLog.Record(session, "FakeTool", fatalText);
var recent = ToolErrorLog.Recent(5, "FakeTool");

Check("F17 记账能被读回（同一条：code / fatal / 会话）",
    recent.Any(r => r.Session == session && r.Code == nameof(ToolErrorCode.Fatal) && r.Fatal));

Check("F18 语义单测存在", File.Exists(Path.Combine(root, "Tests", "StudioTest", "ToolErrorTests.cs")));

// ── F19~F21：终结性 vs 可重试（P2-13）────────────────────────────────
//
// 报告原本写「没有 Termination / Failure 之分，红线拒绝会被重试三次」。核实后是**已具备**，
// 但分成两处实现（工具侧 `ToolError.Retryable`、模型侧 `ModelFailure.Retryable`），
// 而且没有任何门禁钉住「哪些码属于终结性」—— 于是加一个新错误码时很容易把它误归到可重试。
// 这三条钉的就是那个边界。

var toolError = Read("src/Core/Models/ToolError.cs");
Check("F19 工具侧：可重试只含瞬时三类（Timeout / UpstreamBroken / NotFound）",
    toolError.Contains("Code is ToolErrorCode.Timeout")
    && toolError.Contains("or ToolErrorCode.UpstreamBroken")
    && toolError.Contains("or ToolErrorCode.NotFound")
    && !toolError.Contains("or ToolErrorCode.BadInput")
    && !toolError.Contains("or ToolErrorCode.NeedLogin")
    && !toolError.Contains("or ToolErrorCode.RateLimited")
    && !toolError.Contains("or ToolErrorCode.PlatformBlocked")
    && !toolError.Contains("or ToolErrorCode.Fatal"),
    "把「参数错 / 要登录 / 被平台拦 / 致命」算进可重试 ⇒ 同一堵墙撞三次，白烧预算");

Check("F20 工具侧：致命与可重试是两个正交判定（Fatal 不许出现在 Retryable 里）",
    toolError.Contains("public bool IsFatal => Code == ToolErrorCode.Fatal")
    && toolError.Contains("public bool Retryable =>"),
    "合成一个 bool 就表达不了「这条既不该重试、也不该继续往下跑」");

var modelRetry = Read("src/Agent/Middlewares/ModelRetry.cs");
Check("F21 模型侧：五类终态 Retryable=false，只有 Transient 为 true",
    modelRetry.Contains("ModelFailureKind.Quota, detail, false")
    && modelRetry.Contains("ModelFailureKind.Auth, detail, false")
    && modelRetry.Contains("ModelFailureKind.ContextOverflow, detail, false")
    && modelRetry.Contains("ModelFailureKind.BadRequest, detail, false")
    && modelRetry.Contains("ModelFailureKind.Transient, detail, true")
    && modelRetry.Contains("ModelFailureKind.Unknown, detail, false"),
    "配额/鉴权/超长/参数错重试毫无意义（等几秒不会充值、原样重发必然再失败）");

// ── F22~F23：中间件两侧对称（P2-18）──────────────────────────────────
//
// 报告原本写「6 组中间件 ×2 是成对复制，应把策略与适配彻底分开」。核实后：**策略早已共享**
// （`XxxMiddlewareFor` 工厂 + `SanitizeMessagesForEndpoint`），剩下的两份适配器是**必需的**——
// `ChatResponse` 与 `IAsyncEnumerable<ChatResponseUpdate>` 的输入形态不同，
// 强行合并要么引入"把流聚合成 response"的额外分配，要么伪造整条流。
// 真正该钉的不是"合并"，而是**两侧的公共步骤不许各写一份**。
var mw = Read("src/Agent/Middlewares/AgentMiddlewares.cs");

Check("F22 两侧共用同一份消息清洗与 PII 处理",
    mw.Contains("SanitizeMessagesForEndpoint(message)")
    && mw.Contains("SanitizeMessagesForEndpoint(messages)")
    && mw.Contains("PiiRedactor.RedactMessagesWithMap")
    && mw.Contains("PiiRedactor.RestoreResponse")
    && mw.Contains("PiiRedactor.RedactMessages("),
    "清洗/脱敏一旦各写一份，改一处漏一处；"
    + "「流式只能脱敏不能还原」是设计差异（逐 chunk 无法还原跨块占位符），不是漏做");

Check("F23 两侧的失败取证对称（400/1214 排障靠它）",
    mw.Split("DumpFailedRequest(").Length - 1 >= 3,
    "只有一侧 dump，另一侧撞 400 时永远查不出根因（定义 1 + 两处调用）");

Console.WriteLine();
Console.WriteLine($"汇总: {pass} PASS / {fail} FAIL");
return fail == 0 ? 0 : 1;
