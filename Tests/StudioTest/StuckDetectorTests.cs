using System.Collections.Generic;
using System.Linq;
using Agent.Middlewares;
using FluentAssertions;
using Microsoft.Extensions.AI;
using Xunit;

namespace StudioTest;

/// <summary>
/// 卡住检测:三件事同时成立才提示(有重复 &amp;&amp;(有失败 || 没新动作)),
/// 且只提示,不拦调用.
///
/// <para>为什么判据是合取而不是"出错就停":出错是常态(路径写错,页面还没到,
/// 参数类型不对),停了就等于把正常的自我纠正也掐死.真正该停下来的是
/// <b>同一个动作反复撞同一堵墙</b>——那时再试一次的概率收益已经接近 0.</para>
/// </summary>
public class StuckDetectorTests
{
    private static readonly StuckOptions Options = new(Enabled: true, Window: 12, Repeat: 3, FailRatio: 0.5, MaxNudges: 2);

    private static ChatMessage Call(string id, string tool, string path)
        => new(ChatRole.Assistant,
            [new FunctionCallContent(id, tool, new Dictionary<string, object?> { ["path"] = path })]);

    private static ChatMessage Result(string id, string text)
        => new(ChatRole.Tool, [new FunctionResultContent(id, text)]);

    private static List<ChatMessage> RepeatedFailing(int times, string path = "docs/a.md")
    {
        var list = new List<ChatMessage>();
        for (var i = 0; i < times; i++)
        {
            list.Add(Call($"c{i}", "ReadFile", path));
            list.Add(Result($"c{i}", "错误：文件不存在 - docs/a.md"));
        }
        return list;
    }

    [Fact]
    public void SameFailingCallRepeated_IsStuck()
    {
        var verdict = StuckDetector.Inspect(RepeatedFailing(6), Options);

        verdict.Stuck.Should().BeTrue();
        verdict.MaxRepeat.Should().Be(6);
        verdict.FailRatio.Should().Be(1.0);
        verdict.Reason.Should().Contain("ReadFile");
        verdict.Reason.Should().Contain("docs/a.md", "提示里要能看出在反复读哪个路径");
    }

    [Fact]
    public void VariedSuccessfulCalls_AreNotStuck()
    {
        var list = new List<ChatMessage>();
        var paths = new[] { "a.md", "b.md", "c.md", "d.md", "e.md", "f.md" };
        for (var i = 0; i < paths.Length; i++)
        {
            list.Add(Call($"c{i}", "ReadFile", paths[i]));
            list.Add(Result($"c{i}", "# 标题\n正文内容"));
        }

        StuckDetector.Inspect(list, Options).Stuck.Should().BeFalse("铺开找文件是正常劳动");
    }

    [Fact]
    public void AllDistinctButAllFailing_IsStuck()
    {
        // 换着花样试,但没有一次成功:典型是环境/参数根本不对
        var list = new List<ChatMessage>();
        for (var i = 0; i < 5; i++)
        {
            list.Add(Call($"c{i}", "RunShellCommand", $"cmd-{i}"));
            list.Add(Result($"c{i}", "执行失败：命令不存在"));
        }

        var verdict = StuckDetector.Inspect(list, Options);

        verdict.Stuck.Should().BeTrue();
        verdict.Success.Should().Be(0);
    }

    [Fact]
    public void ShortWindow_IsNotJudged()
    {
        // 只有 3 次调用:不足以区分"卡住"与"刚开始试"
        StuckDetector.Inspect(RepeatedFailing(3), Options).Stuck.Should().BeFalse();
    }

    // ── 工具发现空转（2026-12-10 事故形态：同工具、参数每次变体、每次"成功"）──

    private static ChatMessage MetaCall(string id, string tool, string desc)
        => new(ChatRole.Assistant,
            [new FunctionCallContent(id, tool, new Dictionary<string, object?> { ["description"] = desc })]);

    [Fact]
    public void MetaToolRepeated_WithVariedArgs_IsStuck()
    {
        // 事故：RequestTools 每次改 description 试探，"同参重复"判据抓不到（参数都不同），
        // 但它原地打转 —— 这正是 34 次 / 310 秒那次死循环。
        var list = new List<ChatMessage>();
        var asks = new[] { "文件写入", "CreateFile", "文件写入 html", "写入文件" };
        for (var i = 0; i < asks.Length; i++)
        {
            list.Add(MetaCall($"c{i}", "RequestTools", asks[i]));
            list.Add(Result($"c{i}", "这些工具已经在挂载中：CreateFile。直接调用即可。"));
        }

        var verdict = StuckDetector.Inspect(list, Options);

        verdict.Stuck.Should().BeTrue("同一元工具反复请求是空转，参数变体不能绕过");
        verdict.Reason.Should().Contain("RequestTools");
        verdict.Reason.Should().Contain("不要", "提示要明确叫停重复请求");
    }

    [Fact]
    public void NormalToolDiscovery_IsNotStuck()
    {
        // 正常路径：FindTools 一次 → RequestTools 一次 → 真的调用业务工具
        var list = new List<ChatMessage>
        {
            MetaCall("c1", "FindTools", "写文件"),
            Result("c1", "匹配：CreateFile"),
            MetaCall("c2", "RequestTools", "CreateFile"),
            Result("c2", "已加载：CreateFile"),
            Call("c3", "CreateFile", "login.html"),
            Result("c3", "已创建"),
        };

        StuckDetector.Inspect(list, Options).Stuck.Should().BeFalse("工具发现是正常路径，不该误报");
    }

    [Fact]
    public void MetaLoopNudge_TellsToCallByName_NotGenericRetry()
    {
        var list = new List<ChatMessage>();
        for (var i = 0; i < 3; i++)
        {
            list.Add(MetaCall($"c{i}", "RequestTools", $"变体{i}"));
            list.Add(Result($"c{i}", "这些工具已经在挂载中：CreateFile。"));
        }

        var verdict = StuckDetector.Inspect(list, Options);
        verdict.MetaLoop.Should().BeTrue();

        var text = StuckDetector.BuildNudge(verdict);
        text.Should().Contain("直接调用");
        text.Should().Contain("不要再 RequestTools");
        text.Should().NotContain("换定位方式", "元工具空转不该给通用的'换路径'建议——它不缺工具");
    }

    [Fact]
    public void DetectMetaLoop_CountsSameMetaToolOnly()
    {
        // 同一个元工具连调 3 次 ⇒ 空转
        StuckDetector.DetectMetaLoop(["RequestTools", "RequestTools", "RequestTools"], 3)
            .Should().Be((true, "RequestTools", 3));

        // 三个**不同**元工具各一次 ⇒ 不算（那是正常的发现流程）
        StuckDetector.DetectMetaLoop(["RequestTools", "FindTools", "GetActiveToolsList"], 3)
            .Stuck.Should().BeFalse();

        // 两次没到阈值 ⇒ 不算
        StuckDetector.DetectMetaLoop(["RequestTools", "RequestTools"], 3)
            .Stuck.Should().BeFalse();

        // 非元工具重复再多也不算（那是正常的业务劳动，交给别的判据）
        StuckDetector.DetectMetaLoop(["ReadFile", "ReadFile", "ReadFile"], 3)
            .Stuck.Should().BeFalse();

        // 空窗口
        StuckDetector.DetectMetaLoop(Array.Empty<string>(), 3).Stuck.Should().BeFalse();
    }

    [Fact]
    public void SameCallRepeatedButSucceeding_IsJudgedOnlyWhenDense()
    {
        // 6 次完全相同的成功调用,窗口里没有别的动作 ⇒ 该提示(结果可复用,别反复读同一个文件)
        var list = new List<ChatMessage>();
        for (var i = 0; i < 6; i++)
        {
            list.Add(Call($"c{i}", "ReadFile", "a.md"));
            list.Add(Result($"c{i}", "内容"));
        }

        StuckDetector.Inspect(list, Options).Stuck.Should().BeTrue();
    }

    [Fact]
    public void Disabled_ShortCircuits()
    {
        var off = Options with { Enabled = false };

        StuckDetector.Inspect(RepeatedFailing(8), off).Stuck.Should().BeFalse();
    }

    [Fact]
    public void Apply_AppendsExactlyOneNudge_AndRespectsCap()
    {
        StuckDetector.ResetNudges();
        var messages = RepeatedFailing(6);

        var first = StuckDetector.Apply(messages, Options);
        first.Count.Should().Be(messages.Count + 1);
        first[^1].Role.Should().Be(ChatRole.User);
        first[^1].Text.Should().Contain("[stuck-check]");

        // 第二次仍会提示(新一轮请求里模型照样卡着)
        StuckDetector.Apply(messages, Options).Count.Should().Be(messages.Count + 1);

        // 第三次超过 MaxNudges=2 ⇒ 原样返回,不再追加
        StuckDetector.Apply(messages, Options).Count.Should().Be(messages.Count);

        StuckDetector.ResetNudges();
    }

    [Fact]
    public void Apply_LeavesHealthyConversationUntouched()
    {
        StuckDetector.ResetNudges();
        var list = new List<ChatMessage> { new(ChatRole.User, "帮我看下这个文件") };
        list.Add(Call("c1", "ReadFile", "a.md"));
        list.Add(Result("c1", "内容"));

        StuckDetector.Apply(list, Options).Should().BeSameAs(list, "没卡住就不该改写请求");
    }

    [Fact]
    public void Nudge_IsExplicitlyNotAUserInstruction()
    {
        var verdict = StuckDetector.Inspect(RepeatedFailing(6), Options);
        var text = StuckDetector.BuildNudge(verdict);

        text.Should().Contain("不是用户的新指令");
        text.Should().Contain("换定位方式");
        text.Should().Contain("汇报");
        text.Should().Contain("已确认的事实");
    }

    [Fact]
    public void Options_ParseOverridesAndIgnoresGarbage()
    {
        var o = StuckOptions.Parse("""
            # 卡住检测
            window=20
            repeat=4
            fails=70
            nudges=1
            window=abc
            """);

        o.Window.Should().Be(20);
        o.Repeat.Should().Be(4);
        o.FailRatio.Should().BeApproximately(0.7, 0.001, "支持直接写 70 表示百分比");
        o.MaxNudges.Should().Be(1);
        o.Enabled.Should().BeTrue();
    }

    [Fact]
    public void Options_ParseOffDisables()
    {
        StuckOptions.Parse("off").Enabled.Should().BeFalse();
        StuckOptions.Parse("on").Enabled.Should().BeTrue();
    }

    [Fact]
    public void NoToolCalls_IsNotStuck()
    {
        var list = new List<ChatMessage> { new(ChatRole.Assistant, "我先说明思路：") };

        StuckDetector.Inspect(list, Options).Stuck.Should().BeFalse();
    }

    // ── 2026-11-17 实测误报:连续追问用户被算成"空转" ─────────────────────
    //
    // 实况日志(09:28:54):一次方案访谈里连问 4 个不同问题(覆盖范围/环境/周期/交付),
    // 被判"同一调用重复 6 次 + 窗口内只有 4 种动作".追问不是空转——
    // 缺信息时提问是正确动作,墙面不会因为提问而移动.

    [Fact]
    public void ConsecutiveAskUser_IsNotStuck()
    {
        var list = new List<ChatMessage>();
        for (var i = 0; i < 6; i++)
        {
            list.Add(new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent($"ask{i}", "AskUser", new Dictionary<string, object?> { ["question"] = $"问题{i}" })]));
            list.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent($"ask{i}", $"用户的回答：答案{i}")]));
        }

        StuckDetector.Inspect(list, Options).Stuck.Should().BeFalse("连续追问是澄清，不是空转");
    }

    [Fact]
    public void AskUser_DoesNotMaskRealRepeat()
    {
        // 提问 + 反复撞同一堵墙 ⇒ 仍然要判卡住
        var list = RepeatedFailing(6);
        list.Add(new ChatMessage(ChatRole.Assistant,
            [new FunctionCallContent("ask1", "AskUser", new Dictionary<string, object?> { ["question"] = "要哪个环境？" })]));
        list.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent("ask1", "用户的回答：测试环境")]));

        StuckDetector.Inspect(list, Options).Stuck.Should().BeTrue();
    }

    [Fact]
    public void Nudge_OffersConcreteAlternative_WhenStuckInShellRecursion()
    {
        // 实测:连做 9 次 Get-ChildItem -Recurse,泛泛的"换定位方式"没有改变行为
        var list = new List<ChatMessage>();
        for (var i = 0; i < 6; i++)
        {
            list.Add(new ChatMessage(ChatRole.Assistant,
            [
                new FunctionCallContent($"c{i}", "run_shell",
                    new Dictionary<string, object?> { ["command"] = "Get-ChildItem -Recurse -File" }),
            ]));
            list.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent($"c{i}", "结果很长")]));
        }

        var verdict = StuckDetector.Inspect(list, Options);
        var text = StuckDetector.BuildNudge(verdict);

        verdict.Stuck.Should().BeTrue();
        text.Should().Contain("SearchFiles", "重复的是 shell 全盘递归时，必须给出具体的替代工具");
        text.Should().Contain("同步", "2026-11-17 定版：搜索同步返回，不再引导它去走后台");
        text.Should().NotContain("background", "还留着后台词，模型会以为那是一条可用路径");
    }

    [Fact]
    public void Nudge_StaysGeneric_WhenRepeatingOtherTools()
    {
        var verdict = StuckDetector.Inspect(RepeatedFailing(6), Options);
        var text = StuckDetector.BuildNudge(verdict);

        text.Should().NotContain("SearchFiles", "其它工具的重复不该被塞进「找文件」建议");
    }

    // ─── 2026-12-04（P1-7）：失败签名 + 停滞率 ───────────────────────────────
    //
    // 旧判据抓不到的形态：模型一直在换文件/换参数（repeat 永远到不了 3），
    // 但每次撞的都是同一堵墙。从"调用次数"看它一直在干活，从"有没有进展"看它原地踏步。

    [Fact]
    public void FailureSignature_IgnoresPathsAndNumbers()
    {
        var a = StuckDetector.FailureSignature("错误：文件不存在 - /docs/a.md（第 3 行）");
        var b = StuckDetector.FailureSignature("错误：文件不存在 - /docs/b.md（第 9 行）");

        a.Should().Be(b, "换了文件/行号仍是同一种失败；签名不一致的话停滞率恒为 0，判据形同虚设");
        a.Should().NotBeEmpty();

        var other = StuckDetector.FailureSignature("错误：权限被拒绝 - /docs/a.md");
        other.Should().NotBe(a, "不同错误类型必须是不同签名，否则会把「换了个错」误判成「没进展」");
    }

    [Fact]
    public void VariedPathsButSameFailure_IsStuck()
    {
        var list = new List<ChatMessage>();
        for (var i = 0; i < 4; i++)
        {
            list.Add(Call($"f{i}", "ReadFile", $"docs/file{i}.md"));
            list.Add(Result($"f{i}", $"错误：文件不存在 - docs/file{i}.md"));
        }
        // 两次成功：避开"全失败"那条旧判据，确保命中的是新的停滞率判据
        list.Add(Call("s1", "ListDirectory", "docs"));
        list.Add(Result("s1", "a.md\nb.md"));
        list.Add(Call("s2", "ListDirectory", "src"));
        list.Add(Result("s2", "main.cs"));

        var verdict = StuckDetector.Inspect(list, Options);

        verdict.Stuck.Should().BeTrue("一直换文件却撞同一堵墙，这是最贵的卡住形态（旧判据完全抓不到）");
        verdict.Stagnation.Should().BeGreaterThan(0.5);
        verdict.RepeatedFailures.Should().BeGreaterThan(0);
        verdict.Reason.Should().Contain("同一种");
    }

    [Fact]
    public void SameFailureButTooFewSamples_IsNotJudged()
    {
        // 3 次同签名失败 + 3 次成功：失败样本不足 MinFailures(4)，不能判
        var list = new List<ChatMessage>();
        for (var i = 0; i < 3; i++)
        {
            list.Add(Call($"f{i}", "ReadFile", $"docs/file{i}.md"));
            list.Add(Result($"f{i}", $"错误：文件不存在 - docs/file{i}.md"));
        }
        for (var i = 0; i < 3; i++)
        {
            list.Add(Call($"s{i}", "ListDirectory", $"dir{i}"));
            list.Add(Result($"s{i}", "ok"));
        }

        StuckDetector.Inspect(list, Options).Stuck.Should().BeFalse(
            "3 次失败里 3 次同签名说明不了什么；阈值太低会在正常排障时误报");
    }

    [Fact]
    public void StagnationThreshold_IsConfigurable()
    {
        var list = new List<ChatMessage>();
        for (var i = 0; i < 4; i++)
        {
            list.Add(Call($"f{i}", "ReadFile", $"docs/file{i}.md"));
            list.Add(Result($"f{i}", $"错误：文件不存在 - docs/file{i}.md"));
        }
        for (var i = 0; i < 2; i++)
        {
            list.Add(Call($"s{i}", "ListDirectory", $"dir{i}"));
            list.Add(Result($"s{i}", "ok"));
        }

        // 停滞率 = 3/4 = 0.75；把阈值抬到 0.9 就不该命中
        var strict = Options with { Stagnation = 0.9 };
        StuckDetector.Inspect(list, strict).Stuck.Should().BeFalse();

        var loose = Options with { Stagnation = 0.5 };
        StuckDetector.Inspect(list, loose).Stuck.Should().BeTrue();
    }
}
