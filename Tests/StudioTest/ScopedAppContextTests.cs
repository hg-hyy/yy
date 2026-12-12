using Core.Models;
using Agent.Tools;
using Core.Services;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 会话级上下文（2026-11-21）：Web 端多人同时用时，工具读到的"当前选中用例/产品"
/// 必须是**自己会话**的那一份，而不是进程级单例。
///
/// <para>钉住三条：① 没有作用域时为 null（调用方回落默认）；② 作用域可嵌套且恢复；
/// ③ 并发两条链路互不可见（这条才是"多人不串台"的本质）。</para>
/// </summary>
public class ScopedAppContextTests
{
    [Fact]
    public void 没有作用域时为空()
    {
        ScopedAppContext.Current.Should().BeNull("桌面/后台不在会话作用域内，调用方回落到默认上下文");
    }

    [Fact]
    public void 作用域内可见且退出后恢复()
    {
        var context = new StudioContext();

        using (ScopedAppContext.Use(context))
        {
            ScopedAppContext.Current.Should().BeSameAs(context);
        }

        ScopedAppContext.Current.Should().BeNull();
    }

    [Fact]
    public void 作用域可嵌套并逐层恢复()
    {
        var outer = new StudioContext();
        var inner = new StudioContext();

        using (ScopedAppContext.Use(outer))
        {
            using (ScopedAppContext.Use(inner))
            {
                ScopedAppContext.Current.Should().BeSameAs(inner);
            }

            ScopedAppContext.Current.Should().BeSameAs(outer, "内层退出要回到外层，不能一路回到 null");
        }

        ScopedAppContext.Current.Should().BeNull();
    }

    [Fact]
    public async Task await之后仍然可见()
    {
        var context = new StudioContext();

        using (ScopedAppContext.Use(context))
        {
            await Task.Delay(20);
            // 工具的调用链是 async，AsyncLocal 必须跨 await 保留，否则"进工具就丢上下文"
            ScopedAppContext.Current.Should().BeSameAs(context);
        }
    }

    [Fact]
    public async Task 并发两条链路互不可见()
    {
        var a = new StudioContext();
        var b = new StudioContext();
        StudioContext? seenByA = null;
        StudioContext? seenByB = null;

        var taskA = Task.Run(async () =>
        {
            using (ScopedAppContext.Use(a))
            {
                await Task.Delay(40);
                seenByA = ScopedAppContext.Current as StudioContext;
            }
        });

        var taskB = Task.Run(async () =>
        {
            using (ScopedAppContext.Use(b))
            {
                await Task.Delay(10);   // 故意和 A 错开，制造"B 先结束"的时序
                seenByB = ScopedAppContext.Current as StudioContext;
            }
        });

        await Task.WhenAll(taskA, taskB);

        seenByA.Should().BeSameAs(a, "A 会话不能读到 B 的上下文");
        seenByB.Should().BeSameAs(b);
        ScopedAppContext.Current.Should().BeNull("主流程不该被子任务的写入污染");
    }

    [Fact]
    public void 工具层确实按会话取上下文()
    {
        // 行为级验证很重（要给 106 个工具造初始状态），这里钉"实现方式"：
        // 工具读的是解析属性，赋值只写默认字段。少一样就是"某处还在往静态字段里塞"。
        var source = Read("src", "Agent", "Tools", "BuiltinTools.cs");

        source.Should().Contain("ScopedAppContext.Current ?? _defaultAppContext",
            "工具必须优先读会话上下文");
        source.Should().NotContain("_appContext = studioInterface",
            "不能再往静态字段赋值（否则会话隔离被绕过）");
        source.Should().Contain("_defaultAppContext = studioInterface");
    }

    [Fact]
    public void 宿主按会话建上下文并暴露诊断接口()
    {
        var source = Read("src", "Agent", "Web", "AgentWebHost.cs");

        source.Should().Contain("ScopedAppContext.Use(ContextOf(key).Context)",
            "每个请求必须把该会话的上下文立起来");
        source.Should().Contain("/v1/contexts", "排障时要能查每个会话的选中项");
        // ★ 2026-12-05：清理点收敛到 ForgetSession（删除与 LRU 淘汰共用一份清单）。
        //   原来这里断言的是删除端点里那句 `contexts.TryRemove(normalized`，重构后
        //   它搬进了 ForgetSession —— 断言要跟着"唯一清理点"走，否则会锁死实现细节。
        source.Should().Contain("contexts.TryRemove(key",
            "删会话/淘汰会话都要回收上下文，别把对象攒在进程里");
        source.Should().Contain("hostedConcrete.OnEvicted = ForgetSession",
            "LRU 淘汰必须走同一份清理清单（旧实现只清 2 张表）");
    }

    private static string Read(params string[] parts)
    {
        var path = Path.Combine(new[] { TestRepo.Root() }.Concat(parts).ToArray());
        File.Exists(path).Should().BeTrue($"文件必须存在: {path}");
        return File.ReadAllText(path);
    }
}
