using Agent.Tools;
using Core.Interfaces;
using Microsoft.Agents.AI;
using System.Collections.Generic;
using System.Linq;

namespace Agent.Providers;


public sealed class TestGenerationContextProvider : OnDemandContextProvider
{
    private readonly IStorageService _storage;
    private readonly ITestCaseTracker _tracker;

    public TestGenerationContextProvider(IStorageService storage, ITestCaseTracker tracker)
    { _storage = storage; _tracker = tracker; }

    protected override string[][] TriggerGroups => IntentLexicon.Groups(IntentLexicon.CtxTestGen);

    protected override ValueTask<AIContext> ProvideAIContextAsync(
        InvokingContext context, CancellationToken ct = default)
    {
        if (!IsTriggered(ExtractUserText(context)))
            return ValueTask.FromResult(new AIContext());

        var parts = new List<string>(2);

        // ── A. 设置页配置的偏好：**每轮都给**
        //      以前这里按 "框架|语言|断言|命名" 做指纹去重，理由是"首次注入就够了"——
        //      但 Instructions 不写进对话历史，第 2 轮模型就看不到它了，
        //      于是同一段对话里前几条用例按 xunit 写、后面几条开始按 NUnit 写。
        //      注意不要与 UnitTestMemory 混为一谈：那边是 AI 从对话里**提取**的偏好，
        //      这里是用户在设置页**配置**的偏好，后者优先级更高、必须一直在场。
        var pref = _storage.ConfigModel.TestPreferences;
        parts.Add($"[测试配置] 框架:{pref.Framework} 语言:{pref.Language}" +
                  $" 断言:{pref.AssertStyle}" +
                  (pref.NamingConvention is not null ? $" 命名:{pref.NamingConvention}" : ""));

        // ── B. tracker 去重列表：只发新增项（这部分本来就是增量语义，保留游标）
        var cases = _tracker.GeneratedCases;
        int prevCount = SessionInjectionTracker.SwapCount(
            context.Session, "tgen_cases", cases.Count);
        var newCases = cases.Skip(prevCount).ToList();

        if (newCases.Count > 0)
            parts.Add($"[新增用例-勿重复] {string.Join(", ", newCases.Select(c => c.CaseName))}");
        else if (prevCount == 0 && cases.Count > 0)
            parts.Add($"[已有用例-勿重复] {string.Join(", ", cases.TakeLast(3).Select(c => c.CaseName))}");

        return ValueTask.FromResult(new AIContext
        {
            Instructions = string.Join("\n", parts)
        });
    }
}
