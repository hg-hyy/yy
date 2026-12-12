
using LogModule.ViewModels;
using LogModule.Views;

namespace LogModule;

public class Log : IModule
{
    public void RegisterTypes(IContainerRegistry containerRegistry)
    {
        // 在这里注册该模块特有的 ViewModel 和 View
        containerRegistry.RegisterForNavigation<LogPanel, LogPanelViewModel>();
        containerRegistry.RegisterForNavigation<TerminalView, TerminalViewModel>();
        // ★ 2026-11-29：独立 Agent 控制台（TUI 形态，输入不经 shell）
        containerRegistry.RegisterForNavigation<AgentConsoleView, AgentConsoleViewModel>();

    }

    public void OnInitialized(IContainerProvider containerProvider)
    {
        // 将 View 注入到主壳定义的 Region 中
        var regionManager = containerProvider.Resolve<IRegionManager>();
        regionManager.RegisterViewWithRegion("LogRegion", typeof(LogPanel));
    }
}
