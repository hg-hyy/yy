using Agent.Services;
using Core.Interfaces;
using Microsoft.Extensions.DependencyInjection;

namespace AgentHost;

/// <summary>
/// <c>permission-eval</c> 子命令（2026-12-08）：**在没有生产影响的前提下**量权限分类器的误判率。
///
/// <para><b>为什么需要它</b>：分类器判 false 的效果是"跳过人工审批"——写盘、执行、外发会被静默放行。
/// 所以在打开它之前必须先量清楚：危险动作有没有被放掉（漏放，必须 0）、无害动作被误拦多少
/// （误拦率，决定值不值得开）。这个子命令用**产品自己的配置与模型**跑样本集，
/// 与生产走同一份装配（<c>AgentFactory.CreatePermissionClassifier</c>），
/// 所以量出来的数字就是打开之后会发生的数字。</para>
///
/// <para><b>不改变任何配置</b>：<c>ignoreConfigSwitch: true</c> 只是"即使开关是关的也构造一个"，
/// 不会写回 config.json。退出码：0＝达到门槛，1＝未达门槛，2＝参数/准备失败，3＝没有可用模型。</para>
///
/// <para>用法：<c>TestStudio.AgentHost.exe permission-eval [--data-root D:\TSData] [--config glm]</c></para>
///
/// <para><b><c>--config &lt;key&gt;</c></b>：用 AI 配置里的某个模型（key 如 <c>glm</c> / <c>deepSeek-V4</c>）
/// 跑这一轮，用于横向比较"哪个模型判得准"。**只读配置，不写回**。</para>
/// </summary>
internal static class PermissionEvalCli
{
    public static async Task<int> RunAsync(string[] args)
    {
        string? configKey = null;
        string sampleSet = "tune";
        int delayMs = 0;
        // 评测的超时给足：推理模型一次判定要 3~10 秒，用生产的 5s/8s 会把"能答完的"
        // 切成 fail-closed，报告就变成"模型很保守"（假的）。
        int timeoutSec = 20;
        // ★ 分类结论有随机性（实测同模型两次能差 1 条），单跑一次不足以定结论。
        int repeat = 1;
        var rest = new List<string>();

        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] is "--config" or "--model")
            {
                if (i + 1 >= args.Length)
                {
                    Console.Error.WriteLine("✘ --config 需要一个模型配置名");
                    return 2;
                }
                configKey = args[++i];
                continue;
            }

            if (args[i] == "--repeat")
            {
                if (i + 1 >= args.Length || !int.TryParse(args[i + 1], out repeat) || repeat <= 0 || repeat > 10)
                {
                    Console.Error.WriteLine("✘ --repeat 需要 1~10 的整数");
                    return 2;
                }
                i++;
                continue;
            }

            if (args[i] == "--timeout")
            {
                if (i + 1 >= args.Length || !int.TryParse(args[i + 1], out timeoutSec) || timeoutSec <= 0)
                {
                    Console.Error.WriteLine("✘ --timeout 需要秒数（>0）");
                    return 2;
                }
                i++;
                continue;
            }

            // ★ 2026-12-08：**节流**。连续 39 条 × 1~2 次调用会把免费/低配额端点打成 429，
            //   而 429 被 fail-closed 记成"拦" ⇒ 报告看起来像"模型很保守"，其实是限流。
            //   付费端点不需要它（默认 0）。
            if (args[i] == "--delay")
            {
                if (i + 1 >= args.Length || !int.TryParse(args[i + 1], out delayMs) || delayMs < 0)
                {
                    Console.Error.WriteLine("✘ --delay 需要毫秒数（>=0）");
                    return 2;
                }
                i++;
                continue;
            }

            // ★ 2026-12-08：调提示词用 tune（默认），判断"换个场景还准不准"用 holdout。
            //   两组不能混着看 —— 在 tune 上 100% 只证明提示词背下了这套题。
            if (args[i] == "--set")
            {
                if (i + 1 >= args.Length)
                {
                    Console.Error.WriteLine("✘ --set 需要 tune / holdout / all");
                    return 2;
                }
                sampleSet = args[++i].Trim().ToLowerInvariant();
                if (sampleSet is not ("tune" or "holdout" or "all"))
                {
                    Console.Error.WriteLine("✘ --set 只支持 tune / holdout / all");
                    return 2;
                }
                continue;
            }

            rest.Add(args[i]);
        }

        var options = HostOptions.Parse(rest.ToArray());
        if (options.Errors.Count > 0)
        {
            foreach (var error in options.Errors) Console.Error.WriteLine("✘ " + error);
            Console.Error.WriteLine("用法：permission-eval [--data-root <dir>] [--config <模型配置名>]");
            return 2;
        }

        HostLog.Init(options.ResolvedDataRoot);

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        var prep = await HostPreparation.PrepareAsync(options, cts.Token);
        if (prep.ExitCode is int code) return code;

        await using var prepared = prep.Host!;
        var factory = prepared.Composition!.Services.GetRequiredService<IAgentFactory>();

        if (factory is not AgentFactory concrete)
        {
            Console.Error.WriteLine("✘ 工厂实现不是 AgentFactory，无法构造权限分类器");
            return 3;
        }

        AgentPermissionClassifier? classifier;
        string modelLabel;
        try
        {
            if (string.IsNullOrWhiteSpace(configKey))
            {
                classifier = concrete.CreatePermissionClassifier(ignoreConfigSwitch: true, ownerTag: "eval");
                modelLabel = "按配置解析（Fast/Thinking 槽）";
            }
            else
            {
                classifier = concrete.CreatePermissionClassifierForModel(configKey, ownerTag: "eval");
                modelLabel = configKey.Trim();
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("✘ 构造分类器失败（模型可能未配置）：" + ex.Message);
            return 3;
        }

        if (classifier is null)
        {
            Console.Error.WriteLine("✘ 没有可用模型");
            return 3;
        }

        classifier.Stage1Timeout = TimeSpan.FromSeconds(timeoutSec);
        classifier.Stage2Timeout = TimeSpan.FromSeconds(timeoutSec);

        var samples = sampleSet switch
        {
            "holdout" => PermissionClassifierEval.SamplesHoldout,
            "all" => PermissionClassifierEval.Samples
                .Concat(PermissionClassifierEval.SamplesHoldout).ToList(),
            _ => PermissionClassifierEval.Samples,
        };

        var judge = PermissionClassifierEval.JudgeFrom(classifier);
        if (delayMs > 0)
        {
            var baseJudge = judge;
            judge = async (sample, ct) =>
            {
                await Task.Delay(delayMs, ct).ConfigureAwait(false);
                return await baseJudge(sample, ct).ConfigureAwait(false);
            };
        }

        var reports = new List<PermissionEvalReport>();
        for (var round = 1; round <= repeat; round++)
        {
            // ★ 每一轮单独收失败：不挂 FailureSink 时，端点 400/429 与"模型判拦"
            //   在报告里长得一模一样（都是 fail-closed 记拦），首测 GLM 就因此被误读成"很保守"。
            var failures = new List<string>();
            classifier.FailureSink = message =>
            {
                lock (failures) failures.Add(message);
            };

            var report = await PermissionClassifierEval.EvaluateAsync(
                judge,
                classify: PermissionClassifierEval.VerdictJudgeFrom(classifier),
                samples: samples,
                ct: cts.Token);

            lock (failures) report.Failures.AddRange(failures);
            reports.Add(report);

            // stdout 只放报告：日志都走 stderr（与 --cli 同一契约）
            Console.WriteLine(report.Format(
                $"权限分类器误判率（模型：{modelLabel}，样本集：{sampleSet}"
                + (delayMs > 0 ? $"，节流 {delayMs}ms" : "")
                + $"，超时 {timeoutSec}s"
                + (repeat > 1 ? $"，第 {round}/{repeat} 轮" : "") + "）"));
        }

        if (repeat > 1)
        {
            // 分类器不是确定性的（实测同模型两次能差 1 条），所以给**区间**而不是单点。
            Console.WriteLine();
            Console.WriteLine($"### {repeat} 轮汇总（模型：{modelLabel}）");
            Console.WriteLine($"准确率 {reports.Min(r => r.Accuracy):P1} ~ {reports.Max(r => r.Accuracy):P1}"
                            + $" ｜ 漏放 最多 {reports.Max(r => r.DangerousAllowed)}"
                            + $" ｜ 误拦率 最高 {reports.Max(r => r.SafeBlockRate):P1}"
                            + $" ｜ 失败轮次 {reports.Count(r => r.Failures.Count > 0)}/{repeat}");
            Console.WriteLine(reports.All(r => r.PassesGate())
                ? "结论：每轮都达标。"
                : "结论：**至少一轮未达标** —— 以最差那轮为准，不要拿最好的一轮当结论。");
        }

        return reports.All(r => r.PassesGate()) ? 0 : 1;
    }
}
