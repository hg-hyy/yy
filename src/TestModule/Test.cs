using Shared.Services;
using Core.Services;
using Agent.Services;
using Core.IAgentService;
using Core.Interfaces;
using TestModule.ViewModels;
using TestModule.Views;
using TestStudio.Views;
using Tools.Services;

namespace TestModule;

public class Test : IModule
{
    public void RegisterTypes(IContainerRegistry containerRegistry)
    {
        // 在这里注册该模块特有的 ViewModel 和 View

        containerRegistry.RegisterForNavigation<TestRunView, TestRunViewModel>();
        containerRegistry.RegisterForNavigation<PerformanceView, PerformanceViewModel>();
        containerRegistry.RegisterForNavigation<TestCaseView, TestCaseViewModel>();
        containerRegistry.RegisterForNavigation<TestResultView, TestResultViewModel>();
        containerRegistry.RegisterForNavigation<CodegenView, CodegenViewModel>();
        // BugView 通过 ShowDialog("ZenTaoView") 打开配置；同时也被 ConfigView 内嵌复用
        containerRegistry.RegisterDialog<ZenTaoView, ZenTaoViewModel>();
        containerRegistry.RegisterForNavigation<StoryView, StoryViewModel>();
        containerRegistry.RegisterForNavigation<BugView, BugViewModel>();
        containerRegistry.RegisterForNavigation<GenerationPanel, GenerationPanelViewModel>();
        containerRegistry.RegisterForNavigation<FlowView, FlowViewModel>();
        containerRegistry.RegisterForNavigation<MindMapView, MindMapViewModel>();
        containerRegistry.RegisterForNavigation<ConfigView, ConfigViewModel>();
        containerRegistry.RegisterForNavigation<ApiTestView>();

        containerRegistry.RegisterSingleton<ILoginService, LoginService>();
        containerRegistry.RegisterSingleton<IZenTaoService, ZenTaoService>();
        containerRegistry.RegisterSingleton<IXMindService, XMindService>();


        //containerRegistry.RegisterSingleton<IBugTrackerService, BugTrackerService>();
        //containerRegistry.RegisterSingleton<ITestCaseTracker, InMemoryTestCaseTracker>();
        //containerRegistry.RegisterSingleton<TestBridgeProvider>();
        //containerRegistry.RegisterSingleton<TestProvider>();
        //containerRegistry.RegisterSingleton<IPlaywrightTools, PlaywrightTools>();
        //containerRegistry.RegisterSingleton<IPerfTestService, PerfTestService>();
        //containerRegistry.RegisterSingleton<IGenerateService, GenerateService>();
        //containerRegistry.RegisterSingleton<ISosCommandService, SosCommandService>();


        containerRegistry.RegisterSingleton<IApiRepository, ApiRepository>();
        containerRegistry.RegisterSingleton<HttpService>();
        containerRegistry.RegisterSingleton<MqttService>();
        containerRegistry.RegisterSingleton<WebSocketService>();

        // 流程引擎的浏览器/脚本能力（Tools 不能直接引用 Agent/Playwright）
        containerRegistry.RegisterSingleton<IFlowAutomation, FlowBrowserAutomation>();
        containerRegistry.RegisterSingleton<IFlowScriptRunner, FlowScriptRunner>();
        containerRegistry.RegisterSingleton<IFlowService, FlowService>();
        containerRegistry.RegisterSingleton<IPlaywrightCodegenService, PlaywrightCodegenService>();

        containerRegistry.RegisterDialog<UserProfile, UserProfileViewModel>();
    }

    public void OnInitialized(IContainerProvider containerProvider)
    {
        // 将 View 注入到主壳定义的 Region 中
        var regionManager = containerProvider.Resolve<IRegionManager>();
        regionManager.RegisterViewWithRegion("ExplorerRegion", typeof(TestRunView));
        regionManager.RegisterViewWithRegion("ContentRegion", typeof(TestCaseView));
    }
}
