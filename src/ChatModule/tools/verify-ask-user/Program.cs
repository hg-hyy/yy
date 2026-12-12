using Shared.Services;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Windows;
using Agent.Tools;
using Core.Enums;
using Core.Interfaces;
using Core.Models;
using Shared.Extensions;

// ─────────────────────────────────────────────────────────────────────────────
// 无人值守 L2 第 2 项的门禁:Agent 提问必须有界(2026-11-18)
//
// 它防的是"问一句就停一整晚":
// ① 提问工具是同步的 + 弹窗 modal ⇒ 工具线程被钉住,整轮永久停住;
// ② 没人回答却按"用户拒绝"回复 ⇒ 模型要么换个问法再问,要么直接放弃;
// ③ auto 模式名不副实(还在弹窗)⇒ 无人值守白等两分钟/次;
// ④ 取消被伪装成"继续" ⇒ 用户点了停止,agent 却自己拿主意往下做.
// ─────────────────────────────────────────────────────────────────────────────

internal static class Program
{
    private static int _pass, _fail;

    private static void Check(string name, bool ok, string? detail = null)
    {
        if (ok) { _pass++; Console.WriteLine($"PASS {name}"); }
        else
        {
            _fail++;
            Console.WriteLine($"FAIL {name}");
            if (!string.IsNullOrWhiteSpace(detail)) Console.WriteLine("     " + detail);
        }
    }

    [STAThread]
    private static int Main()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        // 提问路径会碰 Application.Current(无它时 MessageBoxEx 直接返回 null)
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };

        string root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "TestStudio.slnx")) && root.Length > 3)
            root = Path.GetDirectoryName(root)!;
        string Read(string rel) => File.ReadAllText(Path.Combine(root, rel));

        var policySrc = Read("src/Core/Models/AskUserPolicy.cs");
        var toolsSrc = Read("src/Agent/Tools/InteractionTools.cs");
        var aggregator = Read("src/Shared/Extensions/EventAggregatorExtensions.cs");
        var svc = Read("src/Shared/Services/DialogServiceEx.cs");   // 2026-12-12：已从 Tools 迁到 Shared
        var vm = Read("src/TestStudio/ViewModels/AskUserDialogViewModel.cs");
        var xaml = Read("src/TestStudio/Views/AskUserDialog.xaml");
        var doc = Read("docs/agent-audit-framework-2026-11-17.md");

        Console.WriteLine("── ① 策略：默认问、有上限、auto 不问 ──────────────────────");

        Check("B1 默认 ask / 120s（不把提问改成默认不问）",
            Regex.IsMatch(policySrc, @"DefaultMode\s*=\s*AskUserMode\.Ask")
            && Regex.IsMatch(policySrc, @"DefaultTimeoutSeconds\s*=\s*120"));

        Check("B2 超时夹取：0/负数回默认，过大有上限",
            AskUserPolicy.Clamp(0) == 120 && AskUserPolicy.Clamp(-1) == 120
            && AskUserPolicy.Clamp(1) == 1 && AskUserPolicy.Clamp(999_999) == 86_400);

        Console.WriteLine();
        Console.WriteLine("── ② 真跑工具：三种「没人回答」必须给出三种说法 ──────────────");

        AskUserPolicy.ConfigureForTests(AskUserMode.Ask, timeoutSeconds: 1);

        var neverDlg = new StubDialogService { AnswerTask = new TaskCompletionSource<AskUserReply?>().Task };
        MessageBoxEx.Initialize(neverDlg);
        var tool = new InteractionTools("Agent", (p, _t, _c) => neverDlg.ShowAskUserAsync(p, _t, _c));

        var sw = Stopwatch.StartNew();
        string timeoutText = tool.AskUser("这次回归覆盖哪个版本？").GetAwaiter().GetResult();
        sw.Stop();

        Check("B3 【验收】模拟无人：1s 超时内返回（旧实现永久挂起）",
            sw.Elapsed < TimeSpan.FromSeconds(30), $"实测 {sw.Elapsed.TotalSeconds:F1}s");

        Check("B4 超时文案说明「未获回答 + 按假设继续 + 不要重复问」",
            timeoutText.Contains("超时") && timeoutText.Contains("假设") && timeoutText.Contains("不要重复问"),
            timeoutText);

        Check("B5 超时文案不含失败/错误/重试（否则模型会原样再问一遍）",
            !new[] { "失败", "错误", "重试" }.Any(timeoutText.Contains), timeoutText);

        // auto:不问,不弹窗
        AskUserPolicy.ConfigureForTests(AskUserMode.Auto);
        var countingDlg = new StubDialogService { AnswerTask = Task.FromResult<AskUserReply?>(new AskUserReply("不该被用到", false)) };
        MessageBoxEx.Initialize(countingDlg);

        string autoText = new InteractionTools("Agent", (p, _t, _c) => countingDlg.ShowAskUserAsync(p, _t, _c)).AskUser("要不要继续？").GetAwaiter().GetResult();

        Check("B6 auto 模式不弹窗、不等待、文案说明「本次不提问」",
            countingDlg.AskUserAsyncCalls == 0 && autoText.Contains("不提问") && autoText.Contains("假设"),
            $"弹窗次数={countingDlg.AskUserAsyncCalls}｜{autoText}");

        // 真人作答
        AskUserPolicy.ConfigureForTests(AskUserMode.Ask, timeoutSeconds: 30);
        var answeringDlg = new StubDialogService { AnswerTask = Task.FromResult<AskUserReply?>(new AskUserReply("方案 A", false)) };
        MessageBoxEx.Initialize(answeringDlg);

        string humanText = new InteractionTools("Agent", (p, _t, _c) => answeringDlg.ShowAskUserAsync(p, _t, _c)).AskUser("选哪个？", "方案 A|方案 B").GetAwaiter().GetResult();

        Check("B7 真人作答原样回给模型（措辞不变）",
            humanText == "用户的回答：方案 A", humanText);

        // 无通道:stub 返回 null
        var noChannelDlg = new StubDialogService { AnswerTask = Task.FromResult<AskUserReply?>(null) };
        MessageBoxEx.Initialize(noChannelDlg);
        string noChannelText = new InteractionTools("Agent", (p, _t, _c) => noChannelDlg.ShowAskUserAsync(p, _t, _c)).AskUser("有人吗？").GetAwaiter().GetResult();

        Check("B8 没有通道时的说法与「用户拒绝」不同（后者会让模型换问法）",
            noChannelText.Contains("提问通道") && !noChannelText.Contains("用户没有回答"), noChannelText);

        // 提问次数上限仍然生效
        var okDlg = new StubDialogService { AnswerTask = Task.FromResult<AskUserReply?>(new AskUserReply("ok", false)) };
        MessageBoxEx.Initialize(okDlg);
        var capped = new InteractionTools("上限测试", (p, _t, _c) => okDlg.ShowAskUserAsync(p, _t, _c));
        var results = Enumerable.Range(1, InteractionTools.MaxAsksPerRun + 1)
            .Select(i => capped.AskUser($"第{i}问").GetAwaiter().GetResult()).ToList();

        Check("B9 单实例提问上限仍生效（超限后不再弹窗）",
            okDlg.AskUserAsyncCalls == InteractionTools.MaxAsksPerRun
            && results[^1].Contains("上限"), results[^1]);

        Console.WriteLine();
        Console.WriteLine("── ③ 接线：工具/封装/服务/弹窗四处必须同时成立 ─────────────");

        Check("B10 提问工具异步（同步版会把工具线程钉在弹窗上）",
            typeof(InteractionTools).GetMethod("AskUser")?.ReturnType == typeof(Task<string>));

        Check("B11 提问工具走策略（不是自己 await 弹窗）",
            toolsSrc.Contains("AskUserPolicy.WaitAsync(")
            && !toolsSrc.Contains("MessageBoxEx.ShowAskUser(prompt)"));

        // ★ 2026-11-19：先剥掉注释再判。原实现直接扫全文，于是"注释里提到 Dispatcher.Invoke"
        //   也会让这条红 —— 而这个文件里恰好有一段解释"为什么不能用 Invoke"的注释。
        //   判据看的是**代码**，不是说明文字。
        static string StripComments(string src) => Regex.Replace(
            src, @"//[^\n]*|/\*[\s\S]*?\*/", "", RegexOptions.Multiline);
        string aggregatorCode = StripComments(aggregator);

        Check("B12 封装层提供异步入口，且提问不再走 Dispatcher.Invoke",
            aggregatorCode.Contains("ShowAskUserAsync")
            && !Regex.IsMatch(aggregatorCode, @"ShowAskUserAsync[\s\S]{0,600}Dispatcher\.Invoke"));

        Check("B13 弹窗服务覆写了异步版本（否则退化成同步实现 = 会挂住）",
            svc.Contains("public Task<AskUserReply?> ShowAskUserAsync")
            && svc.Contains("Dispatcher.BeginInvoke"));

        Check("B14 弹窗自己到点关闭（服务侧放弃等待后不能留在屏幕上）",
            vm.Contains("RequestClose.Invoke") && vm.Contains("\"timedOut\"") && vm.Contains("countdownTimer"));

        Check("B15 倒计时可见（超时不能悄悄发生）",
            xaml.Contains("{Binding AutoCloseHint}") && vm.Contains("AutoCloseHint"));

        Check("B16 配置可运维（logs/ask-user.txt + 环境变量覆盖）",
            policySrc.Contains("ask-user.txt") && policySrc.Contains("TESTSTUDIO_ASK_USER_MODE"));

        Check("B17 审计文档记录了这一项", doc.Contains("ask-user.txt"));

        AskUserPolicy.ResetForTests();

        Console.WriteLine();
        Console.WriteLine($"汇总: {_pass} PASS / {_fail} FAIL");
        return _fail == 0 ? 0 : 1;
    }
}

/// <summary>弹窗桩:默认立即作答;<see cref="AnswerTask"/> 可换成"永不返回"来模拟无人.</summary>
internal sealed class StubDialogService : IDialogServiceEx
{
    public int AskUserAsyncCalls;
    public Task<AskUserReply?> AnswerTask { get; set; } = Task.FromResult<AskUserReply?>(null);

    public bool ShowConfirmAsync(string title, string message, MessageBoxType type, bool mode) => true;

    public bool ShowToolApproval(ToolApprovalPrompt prompt) => true;

    public string? ShowAskUser(AgentAskUserPrompt prompt) => AnswerTask.GetAwaiter().GetResult()?.Answer;

    public Task<AskUserReply?> ShowAskUserAsync(AgentAskUserPrompt prompt, int timeoutSec, CancellationToken ct = default)
    {
        AskUserAsyncCalls++;
        return AnswerTask;
    }
}
