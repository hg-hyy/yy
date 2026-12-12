using ChatModule.ViewModels;
using ChatModule.Views;

namespace ChatModule;

public class Chat : IModule
{
    public void RegisterTypes(IContainerRegistry containerRegistry)
    {
        // 在这里注册该模块特有的 ViewModel 和 View
        containerRegistry.RegisterForNavigation<ChatPanel, ChatPanelViewModel>();
        containerRegistry.RegisterForNavigation<AiManagerView, AiManagerViewModel>();
        containerRegistry.RegisterForNavigation<TestPanel, TestPanelViewModel>();
    }

    public void OnInitialized(IContainerProvider containerProvider)
    {
        // 将 View 注入到主壳定义的 Region 中
        var regionManager = containerProvider.Resolve<IRegionManager>();
        regionManager.RegisterViewWithRegion("ChatRegion", typeof(ChatPanel));
    }
}