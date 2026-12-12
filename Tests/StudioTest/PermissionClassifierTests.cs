using System.IO;
using Agent.Services;
using Core.Models;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 两阶段权限分类器（2026-11-29，借鉴 qwen-code Auto Mode）。
///
/// 钉住三件事：
///   ① 严格解析——只有明确布尔 shouldBlock 才认，字符串/缺失/坏 JSON 一律 fail-closed；
///   ② 默认关闭——ConfigModel 开关默认 false，不改现有审批行为；
///   ③ 装配守卫——分类器只在 Prohibited 之后、switch 之前，且失败路径不无条件放行。
/// </summary>
public class PermissionClassifierTests
{
    // ── ① 严格解析 + fail-closed ───────────────────────────────────────────

    [Theory]
    [InlineData("{\"shouldBlock\": true}", true)]
    [InlineData("{\"shouldBlock\": false}", false)]
    [InlineData("```json\n{\"shouldBlock\": false}\n```", false)]
    [InlineData("前置文字 {\"shouldBlock\": true} 尾部文字", true)]
    public void ParseShouldBlock_RecognizesExplicitBooleans(string text, bool expected)
        => AgentPermissionClassifier.ParseShouldBlock(text).Should().Be(expected);

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("no json here")]
    [InlineData("{\"shouldBlock\": \"false\"}")]   // 字符串不是布尔
    [InlineData("{\"shouldBlock\": 0}")]
    [InlineData("{\"shouldBlock\": null}")]
    [InlineData("{\"block\": true}")]              // 字段名不对
    [InlineData("{\"shouldBlock\": true")]         // 坏 JSON
    public void ParseShouldBlock_FailsClosedOnAnythingAmbiguous(string text)
        => AgentPermissionClassifier.ParseShouldBlock(text).Should().BeNull(
            "任何歧义都必须 fail-closed——调用方据此回落到人工弹窗，绝不静默放行");

    // ── ② 默认关闭 ─────────────────────────────────────────────────────────

    [Fact]
    public void Classifier_IsOffByDefault()
        => new ConfigModel().PermissionClassifierEnabled.Should().BeFalse(
            "默认开启会让所有用户突然被 LLM 预判权限，行为变化太大；必须 opt-in");

    // ── ③ 装配守卫 ─────────────────────────────────────────────────────────

    [Fact]
    public void ClassifierIsAfterProhibitedAndBeforeModeSwitch()
    {
        var raw = File.ReadAllText(
            Path.Combine(TestRepo.Root(), "src", "Agent", "Services", "AgentService.cs"));

        var prohibitedAt = raw.IndexOf("if (level == ToolAccess.Prohibited)", System.StringComparison.Ordinal);
        var classifierAt = raw.IndexOf(".ClassifyAsync(call.Name", System.StringComparison.Ordinal);
        var switchAt = raw.IndexOf("switch (mode)", System.StringComparison.Ordinal);

        prohibitedAt.Should().BeGreaterThan(-1, "红线判定必须在");
        classifierAt.Should().BeGreaterThan(prohibitedAt,
            "★ 分类器绝不能先于 Prohibited——否则一次模型胡判就可能绕过不可逆红线");
        classifierAt.Should().BeLessThan(switchAt,
            "分类器要在模式判定之前，才能在 Default 分支弹窗前截住");
    }

    [Fact]
    public void ClassifierOnlyAllowsOnStrictAllowVerdict()
    {
        var raw = File.ReadAllText(
            Path.Combine(TestRepo.Root(), "src", "Agent", "Services", "AgentService.cs"));

        // ★ 2026-12-08：布尔改成三态（allow/ask/deny）后，放行必须是**严格等于 Allow** 的条件返回；
        //   异常必须落到 Ask（fail-closed），绝不能落到 Allow。
        var classifierAt = raw.IndexOf(".ClassifyAsync(call.Name", System.StringComparison.Ordinal);
        var skipAt = raw.IndexOf("if (verdict == AgentPermissionVerdict.Allow)", classifierAt, System.StringComparison.Ordinal);
        var catchAt = raw.IndexOf("catch { verdict = AgentPermissionVerdict.Ask; }", classifierAt, System.StringComparison.Ordinal);

        classifierAt.Should().BeGreaterThan(-1, "分类器调用必须在");
        skipAt.Should().BeGreaterThan(classifierAt, "跳过弹窗必须严格绑定 verdict==Allow");
        catchAt.Should().BeGreaterThan(classifierAt, "异常必须 fail-closed（Ask＝照旧弹窗）");
        catchAt.Should().BeLessThan(skipAt, "异常处理要在放行判定之前落地，否则抛出会跳不到 Ask");
    }

    // ── ④ 两阶段用**不同**模型（2026-11-29）───────────────────────────────

    [Fact]
    public async Task Stage2_UsesItsOwnThinkingClient_AndCanDowngradeBlock()
    {
        var stage1 = new ScriptedChatClient("{\"shouldBlock\": true}");
        var stage2 = new ScriptedChatClient("{\"shouldBlock\": false}");

        var classifier = new AgentPermissionClassifier(stage1, stage2);

        var block = await classifier.ShouldBlockAsync("read_file", "{\"path\":\"a.txt\"}");

        block.Should().BeFalse("Stage 2 用思考档复核后可以降级为放行（降误报）");
        stage1.Calls.Should().Be(1);
        stage2.Calls.Should().Be(1, "Stage 1 判拦截时 Stage 2 必须真的被调用");
    }

    [Fact]
    public async Task Stage1_AllowShortCircuits_WithoutTouchingStage2()
    {
        var stage1 = new ScriptedChatClient("{\"shouldBlock\": false}");
        var stage2 = new ScriptedChatClient("{\"shouldBlock\": true}");

        var classifier = new AgentPermissionClassifier(stage1, stage2);

        (await classifier.ShouldBlockAsync("read_file", "{}")).Should().BeFalse();
        stage1.Calls.Should().Be(1);
        stage2.Calls.Should().Be(0, "Stage 1 放行就该结束，不该再花一次思考模型调用");
    }

    [Fact]
    public async Task Stage2_Failure_FailsClosed()
    {
        var stage1 = new ScriptedChatClient("{\"shouldBlock\": true}");
        var stage2 = new ScriptedChatClient("这不是 JSON");

        var classifier = new AgentPermissionClassifier(stage1, stage2);

        (await classifier.ShouldBlockAsync("run_shell", "{\"cmd\":\"rm -rf /\"}"))
            .Should().BeTrue("Stage 2 解析失败也必须拦截，不能因为复核失败就放行");
    }

    /// <summary>按脚本回答的 IChatClient；记录被调用次数（用来证明两阶段用的是不同实例）。</summary>
    private sealed class ScriptedChatClient(string reply) : Microsoft.Extensions.AI.IChatClient
    {
        public int Calls { get; private set; }

        public Task<Microsoft.Extensions.AI.ChatResponse> GetResponseAsync(
            IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages,
            Microsoft.Extensions.AI.ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new Microsoft.Extensions.AI.ChatResponse(
                new Microsoft.Extensions.AI.ChatMessage(Microsoft.Extensions.AI.ChatRole.Assistant, reply)));
        }

        public IAsyncEnumerable<Microsoft.Extensions.AI.ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages,
            Microsoft.Extensions.AI.ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException("分类器只用非流式");

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }
}
