using Agent.Interfaces;
using Agent.Providers;
using Agent.Services;
using Agent.Tools;
using Core.Interfaces;
using Core.Models;
using Microsoft.Extensions.DependencyInjection;
using Prism.Events;
using Prism.Navigation.Regions;
using Core.Services;
using Tools.Services;

namespace AgentHost;

/// <summary>
/// 独立宿主的服务图（2026-11-21）。
///
/// <para><b>为什么手写装配而不是复用 Prism 容器</b>：产品的注册表在
/// <c>App.xaml.cs.RegisterTypes</c> 里，和视图/模块耦合，拉不进控制台进程。
/// 这里按 <c>AgentFactory</c> 的构造列表逐个给出实现；凡是"只有 UI 才用得到"的
/// （区域导航），给 null 并保证只在被调用时才炸 —— 启动与聊天都不碰它。</para>
///
/// <para><b>真实实现优先</b>：文档服务、生成服务、性能服务、Playwright 都直接 new 真实现，
/// 不写空壳。因为"空壳能启动"和"空壳能干活"是两件事，后者才是这个宿主存在的理由。</para>
/// </summary>
internal sealed class HostComposition : IAsyncDisposable
{
    private readonly ServiceProvider _provider;

    public IServiceProvider Services => _provider;

    private HostComposition(ServiceProvider provider) => _provider = provider;

    public static HostComposition Build(Action<string> log)
    {
        var services = new ServiceCollection();

        // ── 单例：进程内共享 ────────────────────────────────────────
        var ea = new EventAggregator();
        services.AddSingleton<IEventAggregator>(ea);
        services.AddSingleton<ILogService>(LogService.Instance);

        // 会话索引（2026-12-10）：TUI 的 /resume 要列历史会话，桌面端也用它
        services.AddSingleton(sp => new Agent.Services.SessionStore(sp.GetRequiredService<ILogService>()));
        // 桌面用 StudioContext.Instance 承载"当前选择/用例"；宿主没有选择，用同一个空实例即可
        services.AddSingleton<IStudioInterface>(StudioContext.Instance);

        services.AddSingleton<Core.Interfaces.IDialogServiceEx>(_ => new HeadlessDialogService(log));
        // GenerateService 用的是 Prism 的 IDialogService（ShowDialog("ApprovalView", …)）
        services.AddSingleton<Prism.Dialogs.IDialogService>(_ => new HeadlessPrismDialogService(log));
        // 没有区域导航：只有"打开资源/切页面"这类 UI 工具会用到。
        // 不注册（注册 null 会被 GetRequiredService 当成"没注册"而抛），下面用 GetService 取，取到 null 就传 null。

        // ── 存储 / 文档 ────────────────────────────────────────────
        services.AddSingleton<IDocumentService, HeadlessDocumentService>();
        services.AddSingleton(sp => new Lazy<IDocumentService>(sp.GetRequiredService<IDocumentService>));
        services.AddSingleton<IStorageService, StorageService>(sp => new StorageService(
            sp.GetRequiredService<Lazy<IDocumentService>>(),
            sp.GetRequiredService<IEventAggregator>()));

        // ── 基础服务 ──────────────────────────────────────────────
        services.AddSingleton<IPromptService, PromptService>();
        services.AddSingleton<ISkillService, SkillService>();
        services.AddSingleton<IMcpService, McpService>();
        services.AddSingleton<IA2AService, A2AService>();
        services.AddSingleton<ITestCaseTracker, InMemoryTestCaseTracker>();
        services.AddSingleton<TestBridgeProvider>();
        services.AddSingleton<AgentRegistry>();
        services.AddSingleton<ISosCommandService, SosCommandService>();
        services.AddSingleton<ISosDbService, SosDbService>();
        services.AddSingleton<SosTextIndexService>();

        // ── 执行类（真实现，不用空壳）──────────────────────────────
        services.AddSingleton<IPerfTestService>(_ => new PerfTestService(new PerformanceTestConfig()));
        services.AddSingleton<IPlaywrightTools, PlaywrightTools>();

        // ── 相互依赖：用 Lazy 打断环 ────────────────────────────────
        services.AddSingleton(sp => new Lazy<IAgentFactory>(sp.GetRequiredService<IAgentFactory>));

        services.AddSingleton<ITaskSchedulerService, TaskSchedulerService>(sp => new TaskSchedulerService(
            sp.GetRequiredService<Lazy<IAgentFactory>>(),
            sp.GetRequiredService<IEventAggregator>()));

        services.AddSingleton<IGenerateService, GenerateService>(sp => new GenerateService(
            sp.GetRequiredService<ILogService>(),
            sp.GetRequiredService<IStudioInterface>(),
            sp.GetRequiredService<Prism.Dialogs.IDialogService>(),
            sp.GetRequiredService<IEventAggregator>(),
            sp.GetRequiredService<IDocumentService>(),
            sp.GetRequiredService<Lazy<IAgentFactory>>(),
            sp.GetRequiredService<IStorageService>(),
            sp.GetRequiredService<ITestCaseTracker>(),
            sp.GetRequiredService<IPromptService>()));

        // ── Agent 工厂（顺序＝AgentFactory 的构造签名）───────────────
        services.AddSingleton<IAgentFactory, AgentFactory>(sp => new AgentFactory(
            sp.GetRequiredService<ILogService>(),
            sp.GetRequiredService<TestBridgeProvider>(),
            sp.GetRequiredService<IStorageService>(),
            sp.GetRequiredService<ISkillService>(),
            sp.GetRequiredService<IMcpService>(),
            sp.GetRequiredService<IEventAggregator>(),
            sp.GetRequiredService<ITestCaseTracker>(),
            sp.GetRequiredService<IGenerateService>(),
            sp.GetRequiredService<ITaskSchedulerService>(),
            sp.GetRequiredService<IPlaywrightTools>(),
            sp.GetRequiredService<IStudioInterface>(),
            sp.GetRequiredService<ISosCommandService>(),
            sp.GetRequiredService<ISosDbService>(),
            sp.GetRequiredService<SosTextIndexService>(),
            sp.GetRequiredService<IPromptService>(),
            sp.GetService<IRegionManager>(),   // 无 UI 宿主：null，UI 类工具不可用
            sp.GetRequiredService<IA2AService>()));

        // 一个 key 一个 Agent 实例（Web 会话隔离）
        services.AddSingleton<IHostedAgentService, HostedAgentService>();

        return new HostComposition(services.BuildServiceProvider());
    }

    /// <summary>
    /// 必须异步释放：容器里有 <c>McpService</c> 这类**只实现 IAsyncDisposable** 的实例，
    /// 同步 <c>Dispose()</c> 会直接抛「type only implements IAsyncDisposable」，
    /// 而且这个异常会在异常展开路径上把真正的启动错误盖掉（排查时只看到 Dispose 失败）。
    /// </summary>
    public ValueTask DisposeAsync() => _provider.DisposeAsync();
}
