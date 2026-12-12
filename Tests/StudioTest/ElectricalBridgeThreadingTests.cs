// ─────────────────────────────────────────────────────────────────────────────
// ElectricalBridgeThreadingTests —— 桥的 WPF 跨线程封送回归
//
// 背景（2026-10-18 live 实测）：产品跑起来后 curl /electrical/status 返回
// "调用线程无法访问此对象，因为另一个线程拥有该对象" —— HTTP 线程直接读
// VM.IsCanvasReady（旧实现 → WebView2.CoreWebView2，DispatcherObject）所致。
//
// ★ 2026-11-13 接缝收敛（ICanvasHost）后本测试的语义升级为双重回归：
//   ① VM 只持有 ICanvasHost（普通引用），**不得**再持有 WebView2 控件 ——
//      否则 IsCanvasReady 又会被绑回 DispatcherObject；
//   ② 桥从后台线程读状态仍然不得抛（桥的 OnUi 封送 + VM 侧只读普通字段）。
// ─────────────────────────────────────────────────────────────────────────────

using System.Reflection;
using System.Windows;
using System.Windows.Threading;
using Core.Interfaces;
using ElectricalModule.Services;
using Shared.Services.Canvas;
using ElectricalModule.ViewModels;
using FluentAssertions;
using Moq;
using Prism.Navigation.Regions;
using Xunit;

namespace StudioTest;

[Collection("ElectricalPersistence")]
public class ElectricalBridgeThreadingTests
{
    private static ElectricalDesignViewModel NewVm(IElectricalAiBridge bridge) => new(
        Mock.Of<IAgentFactory>(), Mock.Of<IDialogService>(), Mock.Of<IStorageService>(),
        Mock.Of<IStudioInterface>(), Mock.Of<IElectricalFileService>(), bridge);

    /// <summary>
    /// 反射把 ICanvasHost 塞进 VM 的 _canvas 字段（模拟产品里视图挂上的画布宿主）。
    /// ★ 这里断言字段类型可赋 ICanvasHost —— 接缝契约的进程内守卫：
    ///   谁把 VM 改回持有 WebView2 控件，本测试立刻红。
    /// </summary>
    private static void InjectCanvasHost(ElectricalDesignViewModel vm, ICanvasHost host)
    {
        var f = typeof(ElectricalDesignViewModel).GetField("_canvas",
            BindingFlags.NonPublic | BindingFlags.Instance);
        f.Should().NotBeNull("VM 必须保留 _canvas 宿主字段");
        typeof(ICanvasHost).IsAssignableFrom(f!.FieldType)
            .Should().BeTrue($"VM 的画布字段必须是 ICanvasHost，实际 {f.FieldType.Name}");
        f.SetValue(vm, host);
    }

    /// <summary>最小宿主桩：IsReady 是普通字段，故意不涉及任何 DispatcherObject。</summary>
    private sealed class StubCanvasHost : ICanvasHost
    {
        public StubCanvasHost(bool ready) => IsReady = ready;

        public bool IsReady { get; }
        public bool IsBooted => false;

        public event EventHandler<string>? MessageReceived { add { } remove { } }
        public event EventHandler<bool>? NavigationCompleted { add { } remove { } }

        public Task<bool> InitializeAsync() => Task.FromResult(true);
        public Task<string> ExecuteScriptAsync(string script) => Task.FromResult("null");
        public Task<string?> TryExecuteScriptAsync(string script) => Task.FromResult<string?>(null);
        public void Focus() { }
        public Task<bool> PrintToPdfAsync(string filePath, CanvasPrintOptions options) => Task.FromResult(false);
    }

    [Fact]
    public void StatusReads_FromBackgroundThread_DoNotThrow_CrossThread()
    {
        var bridge = new ElectricalAiBridge(Mock.Of<IRegionManager>());
        var vm = NewVm(bridge);
        vm.StatusText = "UI 线程状态";

        // ★ 2026-12-07：用**进程内唯一 WPF 宿主**当"UI 线程"，不再自建 Application。
        //   旧实现用反射把 Application.Current 置空再 new —— 但 WPF 内部的"已创建"标志
        //   不会因此复位，之后任何 new Application() 都抛「不能创建多个实例」，
        //   实测连带 21 条 MainWindow 用例 + 2 条 QuestionNavigator 用例一起红。
        //   宿主线程常驻泵消息，"UI 线程"语义（与产品里 SetCanvasHost 的调用线程一致）不变。
        WpfTestApp.EnsureStarted();
        WpfTestApp.RunOnUi(() => InjectCanvasHost(vm, new StubCanvasHost(ready: false)));

        // 测试线程 = 模拟 HTTP 线程池线程：逐个读桥状态
        Exception? caught = null;
        bool canvasReady = true;
        string? proj = "x";
        int tabs = -1;
        IReadOnlyList<string> names = Array.Empty<string>();
        try
        {
            canvasReady = bridge.IsCanvasReady;                       // ← 历史上这里抛
            proj = bridge.CurrentProjectName;
            tabs = bridge.OpenTabCount;
            names = bridge.WorkspaceProjectNames;
        }
        catch (Exception ex) { caught = ex; }

        caught.Should().BeNull($"跨线程读桥状态不应抛异常（live bug 回归）: {caught?.Message}");
        canvasReady.Should().BeFalse("桩宿主 IsReady=false（对应画布尚未就绪）");
        tabs.Should().Be(0);
        names.Should().NotBeEmpty("VM ctor 会播种内置演示工程（DemoProjectService.EnsureSeeded）");
    }

}
