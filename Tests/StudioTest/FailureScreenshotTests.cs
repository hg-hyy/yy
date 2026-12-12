using Agent.Tools;
using FluentAssertions;
using Microsoft.Playwright;
using System.Reflection;
using Xunit;

namespace StudioTest;

/// <summary>
/// 「工具失败自动截图」在 2026-12-02 之前是个<b>空壳</b>：建目录、拼文件名，然后
/// <c>await Task.CompletedTask</c>，还留着一行 <c>TODO</c> —— 一张图都没截过，异常也全吞。
/// 这一组用例钉住真正的行为，防止它退回"看起来有、其实没有"。
///
/// <para>用 <see cref="DispatchProxy"/> 造一个假 <see cref="IPage"/>：只拦
/// <c>ScreenshotAsync</c>（往 <c>Path</c> 写 PNG 头并计数）与 <c>IsClosed</c>，
/// 其余成员返回默认值 —— 起真浏览器验一条"截图失败兜底"的用例不划算。</para>
/// </summary>
public class FailureScreenshotTests
{
    private static readonly byte[] PngMagic = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    [Fact]
    public async Task WithoutPage_ReturnsNull()
    {
        var tools = new PlaywrightTools(null!);   // 从未 SetPage：_page 为 null

        // ★ 走显式 owner 而不是公共入口：公共入口查的是进程级"最后 SetPage 的实例"，
        //   同类的其它用例可能留下还没被 GC 回收的实例 ⇒ 结论随执行顺序变。
        var path = await PlaywrightTools.CaptureFromOwnerAsync(
            tools, "NoPage_" + Unique(), TestContext.Current.CancellationToken);

        path.Should().BeNull("没有页面就没有现场可截，不该返回一个不存在的路径");
    }

    [Fact]
    public async Task WithOpenPage_WritesPngAndReturnsPath()
    {
        var page = DispatchProxy.Create<IPage, FakePage>();
        var fake = (FakePage)(object)page;

        var tools = new PlaywrightTools(null!);
        tools.SetPage(page);

        var path = await PlaywrightTools.TryCaptureFailureScreenshotAsync("Shot_" + Unique(), TestContext.Current.CancellationToken);

        path.Should().NotBeNull("有打开的页面就该留下现场");
        File.Exists(path!).Should().BeTrue($"返回的路径必须真的存在：{path}");

        // 内容来自假页面写的 PNG 头 ⇒ 证明"确实调了 ScreenshotAsync 并落盘"，
        // 而不是像旧实现那样只拼了个文件名。
        File.ReadAllBytes(path!).Take(8).Should().Equal(PngMagic);
        fake.ScreenshotCalls.Should().Be(1);

        TryDelete(path!);
    }

    [Fact]
    public async Task SameToolWithinAMinute_IsCapturedOnlyOnce()
    {
        var page = DispatchProxy.Create<IPage, FakePage>();
        var fake = (FakePage)(object)page;

        var tools = new PlaywrightTools(null!);
        tools.SetPage(page);

        // 工具名唯一化：节流表是进程级静态的，共用名字会被别的用例预热掉。
        var tool = "Throttle_" + Unique();
        var first = await PlaywrightTools.CaptureFromOwnerAsync(tools, tool, TestContext.Current.CancellationToken);
        var second = await PlaywrightTools.CaptureFromOwnerAsync(tools, tool, TestContext.Current.CancellationToken);

        first.Should().NotBeNull();
        second.Should().BeNull("60 秒内同一工具只留一张，否则批量失败会刷出上百张同页图");
        fake.ScreenshotCalls.Should().Be(1);

        TryDelete(first!);
    }

    [Fact]
    public async Task ClosedPage_ReturnsNull()
    {
        var page = DispatchProxy.Create<IPage, FakePage>();
        var fake = (FakePage)(object)page;
        fake.Closed = true;

        var tools = new PlaywrightTools(null!);
        tools.SetPage(page);

        var path = await PlaywrightTools.CaptureFromOwnerAsync(tools, "Closed_" + Unique(), TestContext.Current.CancellationToken);

        path.Should().BeNull("页面已关闭就去截，只会拿到 TargetClosedException");
        fake.ScreenshotCalls.Should().Be(0);
    }

    [Fact]
    public async Task Cancelled_RunsNothing()
    {
        var page = DispatchProxy.Create<IPage, FakePage>();
        var fake = (FakePage)(object)page;

        var tools = new PlaywrightTools(null!);
        tools.SetPage(page);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var path = await PlaywrightTools.CaptureFromOwnerAsync(tools, "Cancelled_" + Unique(), cts.Token);

        path.Should().BeNull("用户点了停止，不需要现场，也不该再拖 5 秒");
        fake.ScreenshotCalls.Should().Be(0);
    }

    private static string Unique() => Guid.NewGuid().ToString("N")[..8];

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* 清理失败不影响结论 */ }
    }
}

/// <summary>假页面：只实现取证路径真正会碰到的成员。</summary>
public class FakePage : DispatchProxy
{
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    public bool Closed;
    public int ScreenshotCalls;

    /// <summary>GotoAsync 的调用次数与最后一次 URL（2026-12-06：验证"页面来源"接线用）。</summary>
    public int GotoCalls;
    public string? LastGotoUrl;

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        var name = targetMethod?.Name ?? "";

        switch (name)
        {
            case "get_IsClosed":
                return Closed;

            case "GotoAsync":
                {
                    GotoCalls++;
                    LastGotoUrl = args is { Length: > 0 } ? args[0] as string : null;
                    return Task.FromResult<IResponse?>(null);
                }

            case "ScreenshotAsync":
                {
                    ScreenshotCalls++;
                    var path = (args is { Length: > 0 } ? args[0] as PageScreenshotOptions : null)?.Path;
                    if (!string.IsNullOrWhiteSpace(path))
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                        File.WriteAllBytes(path, Png);
                    }
                    return Task.FromResult(Png);
                }

            case "get_Url":
                return "about:blank";
        }

        // 事件订阅（PlaywrightTools.SetPage → BindDialogHandler）直接吞掉
        if (name.StartsWith("add_", StringComparison.Ordinal)
            || name.StartsWith("remove_", StringComparison.Ordinal))
            return null;

        // 其余成员给"无害的默认值"：只走截图链路，不该有人依赖它们
        var returnType = targetMethod?.ReturnType ?? typeof(void);
        if (returnType == typeof(void)) return null;
        if (returnType == typeof(Task)) return Task.CompletedTask;
        if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(Task<>))
        {
            var inner = returnType.GetGenericArguments()[0];
            var value = inner.IsValueType ? Activator.CreateInstance(inner) : null;
            return typeof(Task).GetMethod(nameof(Task.FromResult))!
                .MakeGenericMethod(inner)
                .Invoke(null, [value]);
        }

        return returnType.IsValueType ? Activator.CreateInstance(returnType) : null;
    }
}
