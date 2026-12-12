// ─────────────────────────────────────────────────────────────────────────────
// AiModelResolverTests —— 「哪个任务类型用哪个模型」的解析契约（2026-10-30）
//
// 起因（用户实测）：「AI 增强模型报错」。查下去不是代码坏，是配置只激活了
// Generate 类型，General 类型一个都没激活 —— 解析器按第 3 级「同类型首个」
// 落到 glM-5.3-Flash，而那条配置的令牌已失效（实测 403 InvalidToken）。
//
// 这组测试锁的就是这五级优先级的语义，尤其第 3 级：**同类型但未激活的模型
// 会被选中**。它是单模型老配置能平滑升级的原因，也是最容易踩坑的一级
// （选中的模型用户以为"没用"，实际每次 AI 增强都在用它）。
// 因此 AgentFactory 侧补了"回退到未激活模型也要告警"，见 ResolveActiveConfig。
//
// ★ 纯内存，不碰磁盘/网络，可并行。
// ─────────────────────────────────────────────────────────────────────────────

using Core.Enums;
using Core.Models;
using FluentAssertions;
using Xunit;

namespace StudioTest;

public class AiModelResolverTests
{
    private static Dictionary<string, AiModel> Make(params (string Name, AiTaskType Type, bool Active, string Model)[] defs)
    {
        var d = new Dictionary<string, AiModel>();
        foreach (var (name, type, active, model) in defs)
            d[name] = new AiModel { Model = model, TaskType = type, IsActive = active };
        return d;
    }

    [Fact]
    public void Resolve_ShouldPreferActiveModelOfSameType()
    {
        var models = Make(
            ("gen", AiTaskType.Generate, true, "gen-model"),
            ("general-active", AiTaskType.General, true, "good"),
            ("general-dead", AiTaskType.General, false, "dead"));

        AiModelResolver.Resolve(models, AiTaskType.General)!.Model
            .Should().Be("good", "第 1 级：同类型激活优先，未激活的再靠前也不能选");
    }

    [Fact]
    public void Resolve_ShouldPickFirstSameType_WhenNothingActive()
    {
        // ★ 实测踩坑路径：General 下三条配置全未激活 ⇒ 落到字典里第一个
        var models = Make(
            ("glM-5.3-Flash", AiTaskType.General, false, "GLM-5.3-Flash"),
            ("deepSeek-V4", AiTaskType.General, false, "DeepSeek-V4-Flash-0731"),
            ("jyld", AiTaskType.Generate, true, "qwen3.7-flash"));

        AiModelResolver.Resolve(models, AiTaskType.General, "jyld")!.Model
            .Should().Be("GLM-5.3-Flash",
                "第 3 级：同类型首个。这条会把『没激活』变成『悄悄用了一个你以为没用的模型』，" +
                "所以 AgentFactory 必须对『回退到未激活』告警");
    }

    [Fact]
    public void Resolve_ShouldPreferLastModelName_WithinSameType()
    {
        var models = Make(
            ("a", AiTaskType.General, false, "a"),
            ("b", AiTaskType.General, false, "b"));

        AiModelResolver.Resolve(models, AiTaskType.General, "b")!.Model
            .Should().Be("b", "第 2 级：同类型内上次用的优先，保持粘性");
    }

    [Fact]
    public void Resolve_ShouldFallBackAcrossTypes_ForLegacySingleModelConfig()
    {
        // 老配置：只有一个模型、类型是 Generate、没激活 —— 单模型升级后行为必须不变
        var models = Make(("only", AiTaskType.Generate, false, "only-model"));

        AiModelResolver.Resolve(models, AiTaskType.General, "only")!.Model
            .Should().Be("only-model", "第 4 级：跨类型回退 LastModelName，单模型老配置靠这一级活着");
    }

    [Fact]
    public void Resolve_ShouldReturnNull_OnEmptyConfig()
    {
        AiModelResolver.Resolve(new Dictionary<string, AiModel>(), AiTaskType.General)
            .Should().BeNull("第 6 级：没有任何配置 → null，由调用方抛可读异常");

        AiModelResolver.Resolve(null!, AiTaskType.Chat).Should().BeNull();
    }

    [Fact]
    public void NormalizeActiveModels_ShouldKeepOneActivePerType()
    {
        var models = Make(
            ("a", AiTaskType.General, true, "a"),
            ("b", AiTaskType.General, true, "b"),
            ("c", AiTaskType.Generate, true, "c"));

        AiModelResolver.NormalizeActiveModels(models);

        models["a"].IsActive.Should().BeTrue("靠前的保留");
        models["b"].IsActive.Should().BeFalse("同类型多激活是历史残留，必须收敛");
        models["c"].IsActive.Should().BeTrue("不同类型互不影响");
    }

    [Fact]
    public void Activate_ShouldBeExclusiveWithinType_AndReassignType()
    {
        var models = Make(
            ("a", AiTaskType.General, true, "a"),
            ("b", AiTaskType.Generate, false, "b"));

        // 用户把 b 拿去当 General 用（对话面板里选模型就是这个语义）
        AiModelResolver.Activate(models, "b", AiTaskType.General);

        models["b"].IsActive.Should().BeTrue();
        models["b"].TaskType.Should().Be(AiTaskType.General, "激活即改类型：AiModel.TaskType 是单值字段");
        models["a"].IsActive.Should().BeFalse("同类型互斥");
    }
}
