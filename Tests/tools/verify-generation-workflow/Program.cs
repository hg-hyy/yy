using Agent.Workflow;
using Core.Models;
using Shared.Services;
using Core.Services;

// ════════════════════════════════════════════════════════════════
// verify-generation-workflow — 通用生成工作流（GenerationWorkflow）回归验证
//
// 覆盖 GenerateService 全部生成任务共用的这条图：
//   生成 → AI 审计 → 评分闸门 ⇄ 打回生成（自愈环）
//                        ↘ 人工端口 → 决策 ⇄ 打回生成（人工环）
//
// 用假委托（不调 LLM）验证六种形态：
//   1 Happy      审计 90 → 一次通过
//   2 Retry      审计 40/40/95 → 自动打回 2 次后通过
//   3 Validate   首版结构校验失败 → 按 0 分打回，第二版通过
//   4 Exhaust    审计恒 10 分 → 打满 MaxAttempts 后放行（不死循环）
//   5 Human      人工先驳回再通过 → 生成两次，输出人工通过的那版
//   6 Cancel     token 在生成中断 → 返回失败且不卡住
//
// 用法: dotnet run --project Tests/tools/verify-generation-workflow
// 退出码: 0=全部通过  1=断言失败  2=环境错误
// ════════════════════════════════════════════════════════════════

var stdout = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };
Console.SetOut(stdout);

static string Truncate(string? s, int n) => string.IsNullOrEmpty(s) ? "(空)" : s.Length <= n ? s : s[..n] + "…";

int pass = 0, fail = 0;
void Check(bool ok, string name, string detail)
{
    Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {name} — {Truncate(detail, 160)}");
    if (ok) pass++; else fail++;
}

var log = LogService.Instance;

// ── 用例 1：一次通过 ─────────────────────────────────────────────
{
    Console.WriteLine("\n[1] Happy — 审计 90 分一次通过");
    int genCalls = 0;

    var runner = new GenerationWorkflowRunner(
        generate: (req, feedback, ct) => { genCalls++; return Task.FromResult($"版本{genCalls}"); },
        audit: (pkg, ct) => Task.FromResult(new AIReviewResult { Passed = true, Score = "90", Suggestions = "OK" }),
        log: log);

    var result = await runner.RunAsync(new GenerationRequest
    {
        TaskType = "CASE",
        Title = "用例",
        Prompt = "生成用例",
        RequireHumanApproval = false,
    });

    Check(result.IsSuccess, "IsSuccess", result.IsSuccess.ToString());
    Check(result.Message == "版本1", "输出为第一版内容", result.Message);
    Check(genCalls == 1, "生成仅调用 1 次", $"genCalls={genCalls}");
}

// ── 用例 2：自动打回后通过 ───────────────────────────────────────
{
    Console.WriteLine("\n[2] Retry — 审计 40/40/95，打回两次后通过");
    int genCalls = 0;
    var scores = new Queue<string>(new[] { "40", "40", "95" });

    var runner = new GenerationWorkflowRunner(
        generate: (req, feedback, ct) =>
        {
            genCalls++;
            Console.WriteLine($"      生成第 {genCalls} 次，反馈={Truncate(feedback, 40)}");
            return Task.FromResult($"版本{genCalls}");
        },
        audit: (pkg, ct) => Task.FromResult(new AIReviewResult
        {
            Passed = false,
            Score = scores.Count > 0 ? scores.Dequeue() : "0",
            Suggestions = "补全功能点",
        }),
        log: log);

    var result = await runner.RunAsync(new GenerationRequest
    {
        TaskType = "PLAN",
        Title = "方案",
        Prompt = "生成方案",
        PassScore = 80,
        MaxAttempts = 3,
    });

    Check(result.IsSuccess, "IsSuccess", result.IsSuccess.ToString());
    Check(result.Message == "版本3", "输出为第三版内容", result.Message);
    Check(genCalls == 3, "生成调用 3 次（2 次打回）", $"genCalls={genCalls}");
}

// ── 用例 3：结构校验失败按 0 分打回 ──────────────────────────────
{
    Console.WriteLine("\n[3] Validate — 首版 JSON 非法，按 0 分打回");
    int genCalls = 0;

    var runner = new GenerationWorkflowRunner(
        generate: (req, feedback, ct) => { genCalls++; return Task.FromResult(genCalls == 1 ? "不是JSON" : "[{\"a\":1}]"); },
        // 审计故意给 100 分：验证"结构不合格时高分也过不去"
        audit: (pkg, ct) => Task.FromResult(new AIReviewResult { Passed = true, Score = "100", Suggestions = "完美" }),
        log: log);

    var result = await runner.RunAsync(new GenerationRequest
    {
        TaskType = "CASE",
        Title = "用例",
        Prompt = "生成用例",
        PassScore = 80,
        MaxAttempts = 2,
        Validate = content => content.StartsWith("[") ? null : "顶层不是 JSON 数组",
    });

    Check(result.IsSuccess, "IsSuccess", result.IsSuccess.ToString());
    Check(result.Message == "[{\"a\":1}]", "输出为第二版合法 JSON", result.Message);
    Check(genCalls == 2, "生成调用 2 次（结构校验触发打回）", $"genCalls={genCalls}");
}

// ── 用例 4：打满次数后放行，不死循环 ────────────────────────────
{
    Console.WriteLine("\n[4] Exhaust — 恒 10 分，打满 3 次后放行");
    int genCalls = 0;

    var runner = new GenerationWorkflowRunner(
        generate: (req, feedback, ct) => { genCalls++; return Task.FromResult($"版本{genCalls}"); },
        audit: (pkg, ct) => Task.FromResult(new AIReviewResult { Passed = false, Score = "10", Suggestions = "太差" }),
        log: log);

    var result = await runner.RunAsync(new GenerationRequest
    {
        TaskType = "REPORT",
        Title = "报告",
        Prompt = "生成报告",
        PassScore = 80,
        MaxAttempts = 3,
    });

    Check(result.IsSuccess, "次数用尽仍放行（不阻塞用户）", result.IsSuccess.ToString());
    Check(result.Message == "版本3", "输出最后一版", result.Message);
    Check(genCalls == 3, "生成调用正好 3 次（无死循环）", $"genCalls={genCalls}");
}

// ── 用例 5：人工端口驳回后再通过 ────────────────────────────────
{
    Console.WriteLine("\n[5] Human — 人工先驳回再通过");
    int genCalls = 0;
    int approveCalls = 0;

    var runner = new GenerationWorkflowRunner(
        generate: (req, feedback, ct) => { genCalls++; return Task.FromResult($"版本{genCalls}"); },
        audit: (pkg, ct) => Task.FromResult(new AIReviewResult { Passed = true, Score = "95", Suggestions = "OK" }),
        log: log,
        approve: (pkg, ct) =>
        {
            approveCalls++;
            return Task.FromResult(approveCalls == 1
                ? new HumanDecision { Approved = false, Feedback = "章节缺失，重写" }
                : new HumanDecision { Approved = true, Feedback = "通过" });
        });

    var result = await runner.RunAsync(new GenerationRequest
    {
        TaskType = "PLAN",
        Title = "方案",
        Prompt = "生成方案",
        RequireHumanApproval = true,
    });

    Check(result.IsSuccess, "IsSuccess", result.IsSuccess.ToString());
    Check(result.Message == "版本2", "输出人工通过的第二版", result.Message);
    Check(genCalls == 2 && approveCalls == 2, "生成 2 次 / 审批 2 次", $"gen={genCalls}, approve={approveCalls}");
}

// ── 用例 6：取消 ────────────────────────────────────────────────
{
    Console.WriteLine("\n[6] Cancel — 生成过程中取消");
    using var cts = new CancellationTokenSource();

    var runner = new GenerationWorkflowRunner(
        generate: async (req, feedback, ct) =>
        {
            cts.Cancel();                       // 模拟 AI 调用中途被取消
            ct.ThrowIfCancellationRequested();
            await Task.Delay(1000, ct);
            return "不该到这里";
        },
        audit: (pkg, ct) => Task.FromResult(new AIReviewResult { Passed = true, Score = "90" }),
        log: log);

    var sw = System.Diagnostics.Stopwatch.StartNew();
    var result = await runner.RunAsync(new GenerationRequest
    {
        TaskType = "SCRIPT",
        Title = "脚本",
        Prompt = "生成脚本",
        CancellationToken = cts.Token,
    });
    sw.Stop();

    Check(!result.IsSuccess, "取消后不返回成功", result.IsSuccess.ToString());
    Check(sw.ElapsedMilliseconds < 3000, "取消及时返回（未挂死）", $"{sw.ElapsedMilliseconds}ms");
}

Console.WriteLine($"\n═══ 结果：{pass} 通过 / {fail} 失败 ═══");
return fail == 0 ? 0 : 1;
